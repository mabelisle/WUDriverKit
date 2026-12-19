namespace WUDriverKit.Library;

public sealed record LibraryInfo
{
    public string Manufacturer { get; init; } = "";
    public string Model { get; init; } = "";
    public string WindowsRelease { get; init; } = "";
    public string WindowsBuild { get; init; } = "";
    public string TargetRelease { get; set; } = "";
    /// <summary>"Client" or "Server", from the registry; empty in libraries saved before it was recorded (treated as Client).</summary>
    public string InstallationType { get; init; } = "";
    /// <summary>EditionID from the registry ("Enterprise", "ServerStandard"); tells fe3 which SKU is asking.</summary>
    public string Edition { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public WindowsTarget Target => WindowsTarget.For(this);
    public DateTime CreatedUtc { get; init; }
    public string ToolVersion { get; init; } = "";
    /// <summary>The GUIDs Windows derives from SMBIOS to identify the computer model; OEM-targeted drivers match on them.</summary>
    public List<string> ComputerHardwareIds { get; init; } = [];
    /// <summary>Windows computer name of the laptop the library was scanned on; tells a prep computer it is not that laptop.</summary>
    public string MachineName { get; init; } = "";

    /// <summary>
    /// Same model and, when this library recorded one, the same computer name. A library from before the name was
    /// recorded is trusted on any PC of the same model; its next scan records the name and settles it.
    /// </summary>
    public bool IsSameMachine(LibraryInfo other) =>
        IsSameModel(other)
        && (MachineName.Length == 0 || MachineName.Equals(other.MachineName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Another computer of the type this library was built for: the same model, whatever its computer name.</summary>
    public bool IsSameModel(LibraryInfo other) => Model.Equals(other.Model, StringComparison.OrdinalIgnoreCase);

    public bool MachineNameKnown => MachineName.Length > 0;
}

public sealed record DeviceRecord
{
    public string InstanceId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Class { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public List<string> HardwareIds { get; init; } = [];
    public List<string> CompatibleIds { get; init; } = [];
    public int ProblemCode { get; init; }
    public bool HasProblem => ProblemCode != 0;
    public string MatchingDeviceId { get; init; } = "";
    public string DriverInf { get; init; } = "";
    public string DriverProvider { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public DateTime? DriverDate { get; init; }
    public string DriverDescription { get; init; } = "";
    /// <summary>When Windows last installed a driver on this device (DEVPKEY_Device_InstallDate); not the driver's own date.</summary>
    public DateTime? DriverInstalledUtc { get; init; }

    public bool IsThirdPartyDriver =>
        DriverInf.StartsWith("oem", StringComparison.OrdinalIgnoreCase);

    /// <summary>Extension INFs in the driver store that apply to this device (newest per ExtensionId), read at scan time.</summary>
    public List<InstalledExtension> Extensions { get; init; } = [];
}

public sealed record InstalledExtension
{
    public string InfName { get; init; } = "";
    /// <summary>The INF's ExtensionId; empty in a scan saved before it was recorded.</summary>
    public string ExtensionId { get; init; } = "";
    public string ExtensionKey => Packages.InfFile.ExtensionKeyOf(InfName, ExtensionId);
    public string OemInf { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
}

/// <summary>A driver or firmware update Windows Update offers for this machine.</summary>
public sealed record DriverOffer
{
    public string UpdateId { get; init; } = "";
    public int RevisionNumber { get; init; }
    public string Title { get; init; } = "";
    public string DriverClass { get; init; } = "";
    public string DriverProvider { get; init; } = "";
    public string DriverManufacturer { get; init; } = "";
    public string DriverModel { get; init; } = "";
    public string DriverHardwareId { get; init; } = "";
    public DateTime? DriverVerDate { get; init; }
    public long MaxDownloadSizeBytes { get; init; }
    public bool AutoSelect { get; init; }
    public bool BrowseOnly { get; init; }
    public bool IsDownloaded { get; init; }
    public bool IsFirmware => DriverClass.Equals("Firmware", StringComparison.OrdinalIgnoreCase);
}

public sealed record ScanResult
{
    public DateTime ScannedUtc { get; init; }
    public List<DriverOffer> Offers { get; init; } = [];
    /// <summary>Why Windows Update did not answer (offline, blocked). When set, <see cref="Offers"/> is unknown, not empty.</summary>
    public string? SearchError { get; init; }
}

public sealed record PackageDevice
{
    public string Name { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string InstalledVersion { get; init; } = "";
}

public sealed record PackageInf
{
    public string FileName { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
    public string Class { get; init; } = "";
    /// <summary>The hardware IDs this INF alone supports (a package can bundle a base driver and extensions for other devices).</summary>
    public List<string> HardwareIds { get; init; } = [];
    public bool IsExtension => Class.Equals("Extension", StringComparison.OrdinalIgnoreCase);
    /// <summary>An extension INF's ExtensionId: Windows keeps one extension per ID on a device, whatever the file is called.</summary>
    public string ExtensionId { get; init; } = "";
    public string ExtensionKey => Packages.InfFile.ExtensionKeyOf(FileName, ExtensionId);
}

/// <summary>Written as package.json inside every package folder.</summary>
public sealed record PackageRecord
{
    public string Folder { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Class { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
    public bool IsFirmware { get; init; }
    public string Source { get; init; } = "";
    public bool OfferedAsOptional { get; init; }
    public List<string> UpdateIds { get; init; } = [];
    /// <summary>
    /// The driver model names Windows Update published this package under ("Intel(R) Dynamic Tuning Technology Extension").
    /// A device can carry several extensions at once; the model is what tells a later version of one from the others.
    /// </summary>
    public List<string> PublishedModels { get; init; } = [];
    public string OfferTitle { get; init; } = "";
    /// <summary>WindowsUpdateOffer, WindowsUpdateHistory, or Generated (built from the INF in Windows Update's title style).</summary>
    public string TitleSource { get; init; } = "";
    public string MatchedHardwareId { get; init; } = "";
    public List<PackageDevice> AppliesTo { get; init; } = [];
    /// <summary>Hash of the package's signed catalog files: the identity of this exact build.</summary>
    public string Fingerprint { get; init; } = "";
    public List<PackageInf> Infs { get; init; } = [];
    public List<string> InfFiles { get; init; } = [];
    public List<string> SupportedHardwareIds { get; init; } = [];
    public DateTime AddedUtc { get; init; }
    /// <summary>When the driver was staged on the machine it was collected from.</summary>
    public DateTime? InstalledOn { get; init; }
    /// <summary>Set when the package was retired to History\Superseded.</summary>
    public string SupersededBy { get; init; } = "";
    public DateTime? SupersededUtc { get; init; }
    /// <summary>Set when the user took the package out of the library (it then sits in History\Removed).</summary>
    public DateTime? RemovedUtc { get; init; }
}

/// <summary>A driver update recorded in this machine's Windows Update history.</summary>
public sealed record DriverHistoryEntry(string UpdateId, string Title, DateTime? InstalledUtc);
