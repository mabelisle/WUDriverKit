using System.Runtime.InteropServices;
using System.Text;
using WUDriverKit.Library;

namespace WUDriverKit.Platform;

public interface IPnpInventory
{
    List<DeviceRecord> GetPresentDevices();
}

/// <summary>Reads present PnP devices and their installed-driver facts through CfgMgr32.</summary>
public sealed class PnpInventory : IPnpInventory
{
    private static readonly Guid DeviceGuid = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid DriverGuid = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6");
    private static readonly Guid NameGuid = new("b725f130-47ef-101a-a5f1-02608c9eebac");
    private static readonly Guid InstallGuid = new("83da6326-97a6-4088-9453-a1923f573b29");

    private static readonly DEVPROPKEY Name = new(NameGuid, 10);
    private static readonly DEVPROPKEY DeviceDesc = new(DeviceGuid, 2);
    private static readonly DEVPROPKEY HardwareIds = new(DeviceGuid, 3);
    private static readonly DEVPROPKEY CompatibleIds = new(DeviceGuid, 4);
    private static readonly DEVPROPKEY Class = new(DeviceGuid, 9);
    private static readonly DEVPROPKEY Manufacturer = new(DeviceGuid, 13);
    private static readonly DEVPROPKEY DriverDate = new(DriverGuid, 2);
    private static readonly DEVPROPKEY DriverVersion = new(DriverGuid, 3);
    private static readonly DEVPROPKEY DriverDesc = new(DriverGuid, 4);
    private static readonly DEVPROPKEY DriverInfPath = new(DriverGuid, 5);
    private static readonly DEVPROPKEY MatchingDeviceId = new(DriverGuid, 8);
    private static readonly DEVPROPKEY DriverProvider = new(DriverGuid, 9);
    private static readonly DEVPROPKEY InstallDate = new(InstallGuid, 100);

    private const uint FilterPresent = 0x100;
    private const int BufferSmall = 0x1A;   // CR_BUFFER_SMALL
    private const uint TypeFileTime = 0x10;
    private const uint TypeString = 0x12;
    private const uint TypeStringList = 0x2012;

    public List<DeviceRecord> GetPresentDevices()
    {
        var devices = new List<DeviceRecord>();
        foreach (var id in GetDeviceIds())
        {
            if (CM_Locate_DevNodeW(out var node, id, 0) != 0) continue;
            CM_Get_DevNode_Status(out _, out var problem, node, 0);
            var name = GetString(node, Name);
            devices.Add(new DeviceRecord
            {
                InstanceId = id,
                Name = name.Length > 0 ? name : GetString(node, DeviceDesc),
                Class = GetString(node, Class),
                Manufacturer = GetString(node, Manufacturer),
                HardwareIds = GetList(node, HardwareIds),
                CompatibleIds = GetList(node, CompatibleIds),
                ProblemCode = (int)problem,
                MatchingDeviceId = GetString(node, MatchingDeviceId).ToUpperInvariant(),
                DriverInf = GetString(node, DriverInfPath),
                DriverProvider = GetString(node, DriverProvider),
                DriverVersion = GetString(node, DriverVersion),
                DriverDate = GetDate(node, DriverDate),
                DriverDescription = GetString(node, DriverDesc),
                DriverInstalledUtc = GetTime(node, InstallDate),
            });
        }
        return devices.OrderBy(d => d.Class).ThenBy(d => d.Name).ToList();
    }

    private static IEnumerable<string> GetDeviceIds()
    {
        // The list can grow between the two calls (devices restarting after an install): ask again with room to spare.
        char[] buffer;
        for (var attempt = 1; ; attempt++)
        {
            var sized = CM_Get_Device_ID_List_SizeW(out var length, null, FilterPresent);
            if (sized != 0 || length == 0) throw new InvalidOperationException($"Windows did not return the device list (CfgMgr error {sized}).");
            buffer = new char[length + 4096];
            var listed = CM_Get_Device_ID_ListW(null, buffer, (uint)buffer.Length, FilterPresent);
            if (listed == 0) break;
            if (listed != BufferSmall || attempt == 5) throw new InvalidOperationException($"Windows did not return the device list (CfgMgr error {listed}).");
        }
        foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            yield return id;
    }

    private static (uint Type, byte[] Data)? GetProperty(uint node, DEVPROPKEY key)
    {
        uint size = 0;
        CM_Get_DevNode_PropertyW(node, ref key, out _, null, ref size, 0);
        if (size == 0) return null;
        var data = new byte[size];
        return CM_Get_DevNode_PropertyW(node, ref key, out var type, data, ref size, 0) == 0 ? (type, data) : null;
    }

    private static string GetString(uint node, DEVPROPKEY key) =>
        GetProperty(node, key) is { Type: TypeString } p ? Encoding.Unicode.GetString(p.Data).TrimEnd('\0') : "";

    private static List<string> GetList(uint node, DEVPROPKEY key) =>
        GetProperty(node, key) is { Type: TypeStringList } p
            ? Encoding.Unicode.GetString(p.Data).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.ToUpperInvariant()).ToList()
            : [];

    private static DateTime? GetDate(uint node, DEVPROPKEY key) =>
        GetProperty(node, key) is { Type: TypeFileTime, Data.Length: 8 } p
            ? DateTime.FromFileTimeUtc(BitConverter.ToInt64(p.Data)).Date
            : null;

    private static DateTime? GetTime(uint node, DEVPROPKEY key) =>
        GetProperty(node, key) is { Type: TypeFileTime, Data.Length: 8 } p
            ? DateTime.FromFileTimeUtc(BitConverter.ToInt64(p.Data))
            : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY(Guid fmtid, uint pid)
    {
        public readonly Guid Fmtid = fmtid;
        public readonly uint Pid = pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_PropertyW(uint node, ref DEVPROPKEY key, out uint type,
        [Out] byte[]? buffer, ref uint size, uint flags);
}
