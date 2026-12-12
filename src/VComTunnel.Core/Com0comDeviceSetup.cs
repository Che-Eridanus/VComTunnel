using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace VComTunnel.Core;

internal sealed record Com0comBus(
    string InstanceId, int PairNumber, string? PortA, string? PortB, bool IsCom0com, bool Bound);

internal interface ICom0comDeviceSetup
{
    IReadOnlyList<Com0comBus> Snapshot();
    bool Bind(Com0comBus device, CancellationToken token);
    void RemoveUnbound(Com0comBus device);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsCom0comDeviceSetup : ICom0comDeviceSetup
{
    private const string BusPath = @"SYSTEM\CurrentControlSet\Enum\ROOT\COM0COM";
    private const string Parameters = @"SYSTEM\CurrentControlSet\Services\com0com\Parameters";

    public IReadOnlyList<Com0comBus> Snapshot()
    {
        using var buses = Registry.LocalMachine.OpenSubKey(BusPath);
        if (buses is null)
        {
            return [];
        }

        return buses.GetSubKeyNames().Select(name => ReadBus(buses, name)).ToArray();
    }

    private static Com0comBus ReadBus(RegistryKey buses, string name)
    {
        using var bus = buses.OpenSubKey(name) ?? throw new IOException($"com0com instance {name} disappeared.");
        using var parameters = bus.OpenSubKey("Device Parameters");
        // PortNum is assigned by setupc. It need not equal the PnP instance suffix.
        int number = parameters?.GetValue("PortNum") is int portNum ? portNum : -1;
        bool matches = bus.GetValue("HardwareID") is string[] ids
            && ids.Contains(@"root\com0com", StringComparer.OrdinalIgnoreCase);
        return new Com0comBus(
            $@"ROOT\COM0COM\{name}", number, PortName($"CNCA{number}"), PortName($"CNCB{number}"),
            matches, bus.GetValue("Driver") is not null || bus.GetValue("Service") is not null);
    }

    private static string? PortName(string endpoint)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{Parameters}\{endpoint}");
        return key?.GetValue("PortName") as string;
    }

    public bool Bind(Com0comBus device, CancellationToken token) => ApplyToUnboundDevice(device, remove: false, token);

    public void RemoveUnbound(Com0comBus device) => ApplyToUnboundDevice(device, remove: true, CancellationToken.None);

    private bool ApplyToUnboundDevice(Com0comBus device, bool remove, CancellationToken token)
    {
        var set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == new IntPtr(-1))
        {
            throw LastError("SetupDiCreateDeviceInfoList");
        }

        try
        {
            var info = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            if (!SetupDiOpenDeviceInfoW(set, device.InstanceId, IntPtr.Zero, 0, ref info))
            {
                throw LastError("SetupDiOpenDeviceInfo");
            }

            // Recheck ownership on the opened devnode before either operation.
            const uint started = 0x00000008; // DN_STARTED
            if (!device.IsCom0com || device.Bound || !Snapshot().Contains(device)
                || CM_Get_DevNode_Status(out uint status, out _, info.DevInst, 0) != 0
                || (status & started) != 0)
            {
                throw new InvalidOperationException($"Cannot confirm {device.InstanceId} is still unbound and inactive.");
            }

            if (remove)
            {
                const uint difRemove = 0x00000005;
                if (!SetupDiCallClassInstaller(difRemove, set, ref info))
                {
                    throw LastError("DIF_REMOVE");
                }

                return false;
            }

            // Null driver information selects the best preinstalled match for this
            // instance only. Never call UpdateDriverForPlugAndPlayDevices here.
            token.ThrowIfCancellationRequested();
            if (!DiInstallDevice(IntPtr.Zero, set, ref info, IntPtr.Zero, 0, out bool reboot))
            {
                throw LastError("DiInstallDevice");
            }

            return reboot;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static Win32Exception LastError(string operation)
    {
        int code = Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"{operation} failed (0x{code:X8}): {new Win32Exception(code).Message}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public int Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr parent);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string instanceId, IntPtr parent, uint flags, ref DeviceInfo info);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    [DllImport("newdev.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool DiInstallDevice(IntPtr parent, IntPtr set, ref DeviceInfo info, IntPtr driver, uint flags, out bool reboot);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref DeviceInfo info);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
