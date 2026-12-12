using System.Diagnostics;
using Microsoft.Win32;

namespace VComTunnel.Core;

public sealed class Com0comSetupManager
{
    private static readonly TimeSpan SetupcRunTimeout = TimeSpan.FromSeconds(90);
    internal const string VisiblePortOptions = "EmuBR=no,EmuOverrun=no";
    internal const string BackingPortOptions = "EmuBR=no,EmuOverrun=no";
    private const string SerialCommKey = @"HARDWARE\DEVICEMAP\SERIALCOMM";
    private const string Com0comParametersKey = @"SYSTEM\CurrentControlSet\Services\com0com\Parameters";
    private const string Com0comPortEnumKey = @"SYSTEM\CurrentControlSet\Enum\COM0COM\PORT";

    private readonly ConfigStore _configStore;
    private readonly DependencyDetector _dependencyDetector;
    private readonly IComPortInventory _comPortInventory;
    private readonly Func<string, bool> _endpointOptionsReliable;
    private readonly SemaphoreSlim _createLock = new(1, 1);

    public Com0comSetupManager(
        ConfigStore configStore,
        DependencyDetector dependencyDetector,
        IComPortInventory comPortInventory,
        Func<string, bool>? endpointOptionsReliable = null)
    {
        _configStore = configStore;
        _dependencyDetector = dependencyDetector;
        _comPortInventory = comPortInventory;
        _endpointOptionsReliable = endpointOptionsReliable ?? Com0comEndpointOptionsReliable;
    }

    public IReadOnlyList<Com0comPairInfo> GetPairs() => _comPortInventory.GetCom0comPairs();

    // Plain install updates every ROOT\COM0COM device, including open ports.
    // Register first, then bind the preinstalled driver to just the new instance.
    internal static string BuildInstallArguments(string visiblePort, string backingPort) =>
        $"--no-update install PortName={visiblePort},{VisiblePortOptions} PortName={backingPort},{BackingPortOptions}";

    internal static string BuildCreateHint(TunnelMapping mapping) =>
        mapping.Id.Length > 0 && mapping.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? $"VComTunnel.Cli.exe pair create {mapping.Id}"
            : "Create the pair from the saved mapping in VComTunnel";

    public async Task<SetupcCommandPlan> BuildCreatePlanAsync(string mappingId, CancellationToken cancellationToken = default) =>
        (await PrepareCreateAsync(mappingId, cancellationToken).ConfigureAwait(false)).Plan;

    private async Task<(TunnelMapping Mapping, SetupcCommandPlan Plan)> PrepareCreateAsync(
        string mappingId,
        CancellationToken cancellationToken)
    {
        var mapping = await GetMappingAsync(mappingId, cancellationToken).ConfigureAwait(false);
        if (mapping.Backend is not (TunnelBackend.Com0comHub4com or TunnelBackend.Com0comService))
        {
            throw new InvalidOperationException("Only com0com mappings can create com0com pairs.");
        }

        if (string.IsNullOrWhiteSpace(mapping.BackingPort))
        {
            throw new InvalidOperationException("backingPort is required for com0com pair creation.");
        }

        if (_comPortInventory.GetCom0comPairs().Any(pair => PairMatchesMapping(pair, mapping)))
        {
            throw new InvalidOperationException($"com0com pair {mapping.VisiblePort} <-> {mapping.BackingPort} already exists.");
        }

        var plan = BuildPlan(
            BuildInstallArguments(mapping.VisiblePort, mapping.BackingPort),
            $"Register com0com pair {mapping.VisiblePort} <-> {mapping.BackingPort} (the service must also bind its driver)");
        return (mapping, plan);
    }

    public Task<SetupcCommandRunResult> CreatePairAsync(string mappingId, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Creating com0com pairs requires Windows.");
        }

        return CreatePairAsync(mappingId, RunPlanAsync, SetupcRunTimeout, new WindowsCom0comDeviceSetup(), cancellationToken);
    }

    internal async Task<SetupcCommandRunResult> CreatePairAsync(
        string mappingId,
        Func<SetupcCommandPlan, CancellationToken, Task<SetupcCommandRunResult>> runPlan,
        TimeSpan timeout,
        ICom0comDeviceSetup devices,
        CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        var token = budget.Token;
        string target = mappingId;
        string stage = "registration";
        int? exitCode = null;

        async Task<SetupcCommandRunResult> CreateAsync()
        {
            // Serialize the before/after snapshots. Keep the lock until the native
            // call finishes even if the client stops waiting for its response.
            await _createLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var (mapping, plan) = await PrepareCreateAsync(mappingId, token).ConfigureAwait(false);
                target = $"{mapping.VisiblePort} <-> {mapping.BackingPort}";
                var before = devices.Snapshot();
                token.ThrowIfCancellationRequested();
                var result = await runPlan(plan, token).ConfigureAwait(false);
                exitCode = result.ExitCode;
                token.ThrowIfCancellationRequested();
                if (!result.Ok)
                {
                    return result;
                }

                stage = "driver binding";
                var device = ResolveNewBus(before, devices.Snapshot(), mapping);
                if (!device.Bound)
                {
                    var reboot = await Task.Run(() => BindNewDevice(devices, device, token), token).ConfigureAwait(false);
                    if (reboot)
                    {
                        return result with { Ok = false, Error = $"Windows requires a restart to finish binding {target}." };
                    }
                }

                stage = "waiting for both ports";
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (GetPairs().Any(pair => pair.PairNumber == device.PairNumber
                        && pair.IsComplete && PairMatchesMapping(pair, mapping)))
                    {
                        return result;
                    }

                    await Task.Delay(200, token).ConfigureAwait(false);
                }
            }
            finally
            {
                _createLock.Release();
            }
        }

        try
        {
            return await CreateAsync().WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, exitCode, $"Creating {target} timed out during {stage} after {timeout.TotalSeconds:0.###} seconds. Check the com0com driver and pair status.", target);
        }
    }

    private static Com0comBus ResolveNewBus(
        IReadOnlyList<Com0comBus> before, IReadOnlyList<Com0comBus> after, TunnelMapping mapping)
    {
        var added = after.Where(device => !before.Any(old =>
            string.Equals(old.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (added.Length != 1 || !added[0].IsCom0com || added[0].PairNumber < 0
            || before.Any(old => old.PairNumber == added[0].PairNumber)
            || !string.Equals(added[0].PortA, mapping.VisiblePort, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(added[0].PortB, mapping.BackingPort, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cannot identify a unique new com0com device for {mapping.VisiblePort} <-> {mapping.BackingPort}. No driver was updated.");
        }

        return added[0];
    }

    private bool BindNewDevice(ICom0comDeviceSetup devices, Com0comBus device, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            return devices.Bind(device, token);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            var error = $"Could not bind {device.PortA} <-> {device.PortB} ({device.InstanceId}): {ex.Message}";
            try
            {
                if (devices.Snapshot().Contains(device) && !GetPairs().Any(p => p.PairNumber == device.PairNumber))
                {
                    devices.RemoveUnbound(device);
                }
            }
            catch (Exception cleanup)
            {
                error += $" Cleanup failed: {cleanup.Message}";
            }

            throw new InvalidOperationException(error, ex);
        }
    }

    public async Task<SetupcCommandPlan> BuildRestartPairPlanAsync(
        string mappingId,
        CancellationToken cancellationToken = default)
    {
        var mapping = await GetMappingAsync(mappingId, cancellationToken).ConfigureAwait(false);
        if (mapping.Backend is not (TunnelBackend.Com0comHub4com or TunnelBackend.Com0comService))
        {
            throw new InvalidOperationException("Only com0com mappings can restart a com0com pair.");
        }

        if (string.IsNullOrWhiteSpace(mapping.BackingPort))
        {
            throw new InvalidOperationException("backingPort is required for com0com pair restart.");
        }

        var pair = _comPortInventory.GetCom0comPairs()
            .FirstOrDefault(item => item.IsComplete && PairMatchesMapping(item, mapping))
            ?? throw new InvalidOperationException(
                $"The complete com0com pair for {mapping.VisiblePort} <-> {mapping.BackingPort} was not found.");
        var pnpUtil = _dependencyDetector.FindPnpUtil()
            ?? throw new FileNotFoundException("Windows pnputil.exe was not found.");
        var instanceId = $@"ROOT\COM0COM\{pair.PairNumber:D4}";
        return new SetupcCommandPlan(
            pnpUtil,
            Path.GetDirectoryName(pnpUtil),
            $"/restart-device \"{instanceId}\"",
            RequiresElevation: true,
            $"Restart com0com pair {pair.PairNumber} ({mapping.VisiblePort} <-> {mapping.BackingPort})");
    }

    public async Task<SetupcCommandRunResult> RestartPairAsync(
        string mappingId,
        CancellationToken cancellationToken = default)
    {
        var plan = await BuildRestartPairPlanAsync(mappingId, cancellationToken).ConfigureAwait(false);
        return await RunPlanAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<SetupcCommandPlan> BuildRepairPlans(Com0comPairInfo pair, TunnelMapping mapping)
    {
        if (pair.PairNumber < 0)
        {
            throw new InvalidOperationException("pairNumber must be zero or greater.");
        }

        var portAOptions = BuildPortOptions(pair.PortA, mapping);
        var portBOptions = BuildPortOptions(pair.PortB, mapping);
        var plans = new List<SetupcCommandPlan>(2);
        var endpointA = $"CNCA{pair.PairNumber}";
        if (!_endpointOptionsReliable(endpointA))
        {
            plans.Add(BuildPlan(
                $"change CNCA{pair.PairNumber} {portAOptions}",
                $"Repair com0com pair {pair.PairNumber} endpoint {endpointA}"));
        }

        var endpointB = $"CNCB{pair.PairNumber}";
        if (!_endpointOptionsReliable(endpointB))
        {
            plans.Add(BuildPlan(
                $"change CNCB{pair.PairNumber} {portBOptions}",
                $"Repair com0com pair {pair.PairNumber} endpoint {endpointB}"));
        }

        return plans;
    }

    public async Task<IReadOnlyList<SetupcCommandPlan>> BuildConfiguredPairRepairPlansAsync(
        CancellationToken cancellationToken = default)
    {
        var config = await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var mappings = config.Mappings
            .Where(mapping => mapping.Backend is TunnelBackend.Com0comHub4com or TunnelBackend.Com0comService)
            .Where(mapping => !string.IsNullOrWhiteSpace(mapping.BackingPort))
            .ToArray();

        return _comPortInventory.GetCom0comPairs()
            .Where(pair => pair.IsComplete && mappings.Any(mapping => PairMatchesMapping(pair, mapping)))
            .Select(pair => new
            {
                Pair = pair,
                Mapping = mappings.First(mapping => PairMatchesMapping(pair, mapping))
            })
            .OrderBy(item => item.Pair.PairNumber)
            .SelectMany(item => BuildRepairPlans(item.Pair, item.Mapping))
            .ToArray();
    }

    public async Task<IReadOnlyList<SetupcCommandRunResult>> RepairConfiguredPairsAsync(
        CancellationToken cancellationToken = default)
    {
        var plans = await BuildConfiguredPairRepairPlansAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<SetupcCommandRunResult>(plans.Count);
        foreach (var plan in plans)
        {
            results.Add(await RunPlanAsync(plan, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    public SetupcCommandPlan BuildRemovePlan(int pairNumber)
    {
        if (pairNumber < 0)
        {
            throw new InvalidOperationException("pairNumber must be zero or greater.");
        }

        return BuildPlan($"remove {pairNumber}", $"Remove com0com pair {pairNumber}");
    }

    public async Task<SetupcCommandRunResult> RemovePairAsync(int pairNumber, CancellationToken cancellationToken = default)
    {
        var pair = _comPortInventory.GetCom0comPairs().FirstOrDefault(item => item.PairNumber == pairNumber);
        var staleCleanup = TryRemoveStaleSerialCommValues(pair);
        if (staleCleanup > 0)
        {
            return new SetupcCommandRunResult(
                true,
                0,
                null,
                $"Removed {staleCleanup} stale com0com registry value(s) for pair {pairNumber}");
        }

        var plan = BuildRemovePlan(pairNumber);
        return await RunPlanAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TunnelMapping> GetMappingAsync(string mappingId, CancellationToken cancellationToken)
    {
        var config = await _configStore.LoadAsync(cancellationToken);
        return config.Mappings.FirstOrDefault(m => string.Equals(m.Id, mappingId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Mapping '{mappingId}' was not found.");
    }

    private SetupcCommandPlan BuildPlan(string arguments, string description)
    {
        var setupc = _dependencyDetector.FindSetupc()
            ?? throw new FileNotFoundException("com0com setupc.exe was not found.");

        return new SetupcCommandPlan(
            setupc,
            Path.GetDirectoryName(setupc),
            arguments,
            RequiresElevation: true,
            description);
    }

    private static async Task<SetupcCommandRunResult> RunPlanAsync(
        SetupcCommandPlan plan,
        CancellationToken cancellationToken)
    {
        // The installed Windows service owns driver-level changes so the UI does
        // not need to raise a UAC prompt for every COM add/remove operation.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SetupcRunTimeout);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = plan.FileName,
                Arguments = plan.Arguments,
                WorkingDirectory = string.IsNullOrWhiteSpace(plan.WorkingDirectory)
                    ? Environment.CurrentDirectory
                    : plan.WorkingDirectory,
                // The LocalSystem service is the privilege boundary. Start
                // setupc directly in Session 0 and do not redirect its pipes:
                // ShellExecute can leave an interactive shell child detached
                // from cancellation, while redirected setupc pipes can block
                // before the driver operation reaches SetupAPI.
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            process.Start();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            var commandName = Path.GetFileName(plan.FileName);
            return new SetupcCommandRunResult(
                process.ExitCode == 0,
                process.ExitCode,
                process.ExitCode == 0
                    ? null
                    : $"{commandName} exited with code {process.ExitCode}.",
                plan.Description);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            var commandName = Path.GetFileName(plan.FileName);
            return new SetupcCommandRunResult(
                false,
                null,
                $"{commandName} timed out after {SetupcRunTimeout.TotalSeconds:0} seconds.",
                plan.Description);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return new SetupcCommandRunResult(false, null, ex.Message, plan.Description);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit((int)TimeSpan.FromSeconds(5).TotalMilliseconds);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static bool PairMatchesMapping(Com0comPairInfo pair, TunnelMapping mapping)
    {
        return PairHasPort(pair, mapping.VisiblePort)
            && PairHasPort(pair, mapping.BackingPort);
    }

    private static bool PairHasPort(Com0comPairInfo pair, string? port)
    {
        return !string.IsNullOrWhiteSpace(port)
            && (string.Equals(pair.PortA, port, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.PortB, port, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildPortOptions(string? pairPort, TunnelMapping mapping)
    {
        // The remote UART already provides physical baud pacing. Both com0com
        // endpoints must therefore leave baud emulation disabled: the visible
        // port's DCB still drives RFC2217 line settings, while com0com must pass
        // bytes immediately instead of applying a second local baud-rate timer.
        // Receive-overrun emulation must stay disabled on both endpoints. A flash
        // block is larger than com0com's receive queue, so dropping on overrun can
        // turn one valid SLIP packet into a shorter packet without notifying the
        // serial client. Backpressure is required for a reliable byte transport.
        return string.Equals(pairPort, mapping.BackingPort, StringComparison.OrdinalIgnoreCase)
            ? BackingPortOptions
            : VisiblePortOptions;
    }

    private static bool Com0comEndpointOptionsReliable(string endpoint)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
#pragma warning disable CA1416
            using var key = Registry.LocalMachine.OpenSubKey($@"{Com0comParametersKey}\{endpoint}");
            return key is not null
                && RegistryOptionDisabled(key.GetValue("EmuBR"))
                && RegistryOptionDisabled(key.GetValue("EmuOverrun"));
#pragma warning restore CA1416
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool RegistryOptionDisabled(object? value)
    {
        if (value is null)
        {
            return true;
        }

        try
        {
            return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) == 0;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    private static int TryRemoveStaleSerialCommValues(Com0comPairInfo? pair)
    {
        if (!OperatingSystem.IsWindows() || pair is null || pair.IsComplete)
        {
            return 0;
        }

        var staleValueNames = new[] { pair.DeviceA, pair.DeviceB }
            .Where(valueName => !string.IsNullOrWhiteSpace(valueName))
            .Where(valueName => !Com0comPortInstanceExists(valueName!))
            .Select(valueName => valueName!)
            .ToArray();

        if (staleValueNames.Length == 0)
        {
            return 0;
        }

        try
        {
#pragma warning disable CA1416
            using var key = Registry.LocalMachine.OpenSubKey(SerialCommKey, writable: true);
            if (key is null)
            {
                return 0;
            }

            var removed = 0;
            foreach (var valueName in staleValueNames)
            {
                if (key.GetValue(valueName) is null)
                {
                    continue;
                }

                key.DeleteValue(valueName, throwOnMissingValue: false);
                removed += 1;
            }

            return removed;
#pragma warning restore CA1416
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return 0;
        }
    }

    private static bool Com0comPortInstanceExists(string deviceName)
    {
        if (!TryBuildCom0comPortInstanceName(deviceName, out var instanceName))
        {
            return true;
        }

        try
        {
#pragma warning disable CA1416
            using var key = Registry.LocalMachine.OpenSubKey($@"{Com0comPortEnumKey}\{instanceName}");
            return key is not null;
#pragma warning restore CA1416
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    private static bool TryBuildCom0comPortInstanceName(string deviceName, out string instanceName)
    {
        instanceName = "";
        const string prefix = @"\Device\com0com";
        if (!deviceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || deviceName.Length <= prefix.Length + 1)
        {
            return false;
        }

        var side = deviceName[prefix.Length];
        if (side is not ('1' or '2'))
        {
            return false;
        }

        var pairNumberText = deviceName[(prefix.Length + 1)..];
        if (!int.TryParse(pairNumberText, out var pairNumber))
        {
            return false;
        }

        instanceName = $"{(side == '1' ? "CNCA" : "CNCB")}{pairNumber}";
        return true;
    }
}
