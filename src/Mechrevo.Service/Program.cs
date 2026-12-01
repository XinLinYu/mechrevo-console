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

    public HardwarePipeServerWorker(
        HardwareOrchestrator orchestrator,
        IHostApplicationLifetime lifetime,
        ILogger<HardwarePipeServerWorker> logger)
    {
        _orchestrator = orchestrator;
        _lifetime = lifetime;
        _logger = logger;
        _orchestrator.OsdEventRaised += BroadcastOsdEvent;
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
        // On boot, automatically apply the user's configured startup operating mode without rewriting console-state.json
        try
        {
            var initial = _orchestrator.GetFullState();
            _orchestrator.SetOperatingMode(initial.Takeover.ConfiguredStartupMode, raiseOsd: false, persistState: false);
            _logger.LogInformation("MechrevoConsoleService started. Startup mode applied: {Mode}", initial.Takeover.ConfiguredStartupMode);
        }
        catch (Exception ex)
        {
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
                    return Ok(req.RequestId, _orchestrator.GetFullState());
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
                    return Ok(req.RequestId, _orchestrator.UpdatePerformance(p));
                }
                case IpcConstants.CmdUpdateGeneral:
                {
                    var g = JsonSerializer.Deserialize<GeneralSettings>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdateGeneral(g);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdSetMuxMode:
                {
                    var m = JsonSerializer.Deserialize<MuxDisplayMode>(req.PayloadJson ?? "4");
                    var (ok, msg, st) = _orchestrator.SetMuxMode(m);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdTriggerDisplayOff:
                    _orchestrator.TriggerDisplayOff();
                    return Ok(req.RequestId, true);
                case IpcConstants.CmdUpdateLighting:
                {
                    var l = JsonSerializer.Deserialize<KeyboardLightingSettings>(req.PayloadJson!)!;
                    return Ok(req.RequestId, _orchestrator.UpdateLighting(l));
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
                    return Ok(req.RequestId, _orchestrator.UpdateDisplay(d));
                }
                case IpcConstants.CmdApplyIccProfile:
                {
                    string file = JsonSerializer.Deserialize<string>(req.PayloadJson ?? "\"\"") ?? "";
                    var (ok, st) = _orchestrator.ApplyIccProfile(file);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdResetDisplayColor:
                    return Ok(req.RequestId, _orchestrator.ResetDisplayColor());
                case IpcConstants.CmdSetStartupMode:
                {
                    var sm = JsonSerializer.Deserialize<OperatingMode>(req.PayloadJson ?? "1");
                    return Ok(req.RequestId, _orchestrator.SetStartupMode(sm));
                }
                case IpcConstants.CmdUpdatePreferences:
                {
                    var pr = JsonSerializer.Deserialize<AppPreferences>(req.PayloadJson!)!;
                    return Ok(req.RequestId, _orchestrator.UpdatePreferences(pr));
                }
                case IpcConstants.CmdUpdateAppBindings:
                {
                    var ab = JsonSerializer.Deserialize<AppBindingConfig>(req.PayloadJson!)!;
                    return Ok(req.RequestId, _orchestrator.UpdateAppBindings(ab));
                }
                case IpcConstants.CmdSyncFromHardware:
                    return Ok(req.RequestId, _orchestrator.SyncFromHardware());
                case IpcConstants.CmdSetExperimentalCompatibility:
                {
                    bool enable = JsonSerializer.Deserialize<bool>(req.PayloadJson ?? "false");
                    var (ok, msg, st) = _orchestrator.SetExperimentalCompatibility(enable);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdGetDeepDiagnostics:
                    return Ok(req.RequestId, _orchestrator.CollectDeepDiagnostics(collectedByElevatedService: true));
                case IpcConstants.CmdShutdownService:
                    _logger.LogInformation("Received controlled CmdShutdownService from user session; stopping cleanly with exit code 0.");
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(80);
                        _lifetime.StopApplication();
                    });
                    return Ok(req.RequestId, true);
                default:
                    return new IpcResponse { RequestId = req.RequestId, Success = false, Error = $"Unknown command: {req.Command}" };
            }
        }
        catch (Exception ex)
        {
            return new IpcResponse { RequestId = req.RequestId, Success = false, Error = ex.Message };
        }
    }

    private static IpcResponse Ok(string id, object payload) =>
        new() { RequestId = id, Success = true, PayloadJson = JsonSerializer.Serialize(payload) };
}
