using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WUDriverKit.Packages;

/// <summary>
/// Checks a package the way Windows does at install time: every INF and every file an INF references must have
/// its hash listed in one of the package's signed catalogs. A mismatch means Windows will call the driver unsigned.
/// </summary>
public static class CatalogVerifier
{
    private static readonly string[] Algorithms = ["SHA256", "SHA1"];

    /// <summary>Checks whether the files in a driver package are covered by its catalogs.</summary>
    /// <returns>Files that are not covered by any catalog in the package; empty when the package is intact.</returns>
    public static List<string> FindUncoveredFiles(string packageFolder)
    {
        var catalogs = Directory.GetFiles(packageFolder, "*.cat", SearchOption.AllDirectories);
        var infs = Directory.GetFiles(packageFolder, "*.inf", SearchOption.AllDirectories);
        // A driver without any catalog is unsigned as far as Windows is concerned.
        if (catalogs.Length == 0) return infs.Select(inf => Path.GetRelativePath(packageFolder, inf) + " (the package has no catalog file)").Order().ToList();

        // The hashes below only mean something if the catalog that lists them is itself validly signed: anyone can
        // build a catalog. A catalog that fails is not trusted for any file.
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unsigned = new List<string>();
        foreach (var catalog in catalogs)
        {
            var trust = SignatureStatus(catalog);
            if (trust == 0) listed.UnionWith(ReadMemberTags(catalog));
            else unsigned.Add($"{Path.GetRelativePath(packageFolder, catalog)} (catalog signature not valid: 0x{trust:X8})");
        }
        if (unsigned.Count > 0 && listed.Count == 0) return unsigned.Order().ToList();

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var infPath in Directory.GetFiles(packageFolder, "*.inf", SearchOption.AllDirectories))
        {
            files.Add(infPath);
            var folder = Path.GetDirectoryName(infPath)!;
            foreach (var source in InfFile.Load(infPath).SourceFiles) files.Add(Path.Combine(folder, source));
        }

        var uncovered = new List<string>();
        foreach (var file in files.Where(File.Exists))
        {
            if (file.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) && !IsCovered(file, listed))
            {
                // A CAB named as an INF source disk (printer drivers) is not in the catalog; the files inside it are.
                // A CAB that is in neither state, not listed and not openable, is a damaged file: Waves ships ".cab"
                // files that are no cabinets at all, listed in the catalog, and a copy of one with 64 wrong bytes must be
                // reported as the uncovered file it is, not end the whole check with expand.exe's error.
                try
                {
                    uncovered.AddRange(UncoveredInsideCab(file, listed).Select(inner => Path.GetRelativePath(packageFolder, file) + "\\" + inner));
                }
                catch (InvalidOperationException ex)
                {
                    Log.Detail($"cab not listed in a catalog and not readable as a CAB: {file}: {ex.Message}");
                    uncovered.Add(Path.GetRelativePath(packageFolder, file));
                }
                continue;
            }
            if (!IsCovered(file, listed)) uncovered.Add(Path.GetRelativePath(packageFolder, file));
        }
        return uncovered.Concat(unsigned).Order().ToList();
    }

    /// <summary>
    /// 0 when the catalog file carries a valid Authenticode signature chaining to a trusted root, else the WinVerifyTrust
    /// error (0x800B0100 no signature, 0x800B0109 untrusted root, 0x80096010 tampered...). No revocation lookup and no
    /// network: the check has to give the same answer on an offline laptop.
    /// </summary>
    public static uint SignatureStatus(string catalogPath)
    {
        var file = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = LongPath(catalogPath) };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, filePointer, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(), dwUIChoice = 2 /* none */, fdwRevocationChecks = 0, dwUnionChoice = 1 /* file */,
                pFile = filePointer, dwStateAction = 0, dwProvFlags = 0x10 /* no revocation */ | 0x1000 /* cache-only URL retrieval */,
            };
            var action = GenericVerifyV2;
            return unchecked((uint)WinVerifyTrust(new IntPtr(-1), ref action, ref data));
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    /// <summary>
    /// wintrust opens files by name with the classic 260-character limit, and answers a longer path with 0x80092003
    /// ("file error"), which reads as "catalog not signed". Package folders are long by design (class, provider, device,
    /// version), so a library or bundle a few folders deep crosses the limit: measured, every one of 87 catalogs of an
    /// intact library copy failed that way. The \\?\ form lifts the limit.
    /// </summary>
    internal static string LongPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 248 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static List<string> UncoveredInsideCab(string cab, HashSet<string> listed)
    {
        var temp = Path.Combine(Path.GetTempPath(), "uck-cab-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            new ExpandCabExtractor().Extract(cab, temp);
            return Directory.GetFiles(temp, "*", SearchOption.AllDirectories)
                .Where(inner => !IsCovered(inner, listed))
                .Select(inner => Path.GetRelativePath(temp, inner))
                .ToList();
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static bool IsCovered(string file, HashSet<string> listed)
    {
        try
        {
            return Algorithms.Any(algorithm => listed.Contains(CatalogHash(file, algorithm)));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Security software blocks reads of some drivers (known-vulnerable ones, for example). Unreadable is not
            // the same as tampered: say so and carry on rather than rejecting the package.
            Log.Info($"      ? signature not checked for {Path.GetFileName(file)}: the file cannot be read ({ex.Message.TrimEnd('.')}). Security software may be blocking it.");
            return true;
        }
    }

    /// <summary>Each catalog member's tag is the hex hash of the file it covers.</summary>
    private static List<string> ReadMemberTags(string catalogPath)
    {
        var tags = new List<string>();
        var catalog = CryptCATOpen(LongPath(catalogPath), OpenExisting, IntPtr.Zero, 0, 0);
        if (catalog == IntPtr.Zero || catalog == new IntPtr(-1))
            throw new InvalidOperationException($"Cannot read catalog {Path.GetFileName(catalogPath)} (error {Marshal.GetLastWin32Error()}).");
        try
        {
            for (var member = CryptCATEnumerateMember(catalog, IntPtr.Zero); member != IntPtr.Zero;
                 member = CryptCATEnumerateMember(catalog, member))
            {
                // CRYPTCATMEMBER: DWORD cbStruct, then (after alignment) LPWSTR pwszReferenceTag.
                var tag = Marshal.PtrToStringUni(Marshal.ReadIntPtr(member, IntPtr.Size));
                if (!string.IsNullOrEmpty(tag)) tags.Add(tag);
            }
        }
        finally
        {
            CryptCATClose(catalog);
        }
        return tags;
    }

    /// <summary>The hash Windows uses for catalog lookups: the Authenticode hash for executables, the flat hash otherwise.</summary>
    private static string CatalogHash(string path, string algorithm)
    {
        if (!CryptCATAdminAcquireContext2(out var context, IntPtr.Zero, algorithm, IntPtr.Zero, 0))
            throw new InvalidOperationException($"Cannot start {algorithm} catalog hashing (error {Marshal.GetLastWin32Error()}).");
        try
        {
            // Antivirus can hold a freshly copied binary for a moment.
            FileStream? opened = null;
            PackageBuilder.Retry(() => opened = File.OpenRead(path));
            using var stream = opened!;
            uint size = 0;
            CryptCATAdminCalcHashFromFileHandle2(context, stream.SafeFileHandle, ref size, null, 0);
            var hash = new byte[size];
            if (!CryptCATAdminCalcHashFromFileHandle2(context, stream.SafeFileHandle, ref size, hash, 0))
                throw new InvalidOperationException($"Cannot hash {Path.GetFileName(path)} (error {Marshal.GetLastWin32Error()}).");
            return Convert.ToHexString(hash, 0, (int)size);
        }
        finally
        {
            CryptCATAdminReleaseContext(context, 0);
        }
    }

    private const uint OpenExisting = 0x2;
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WINTRUST_DATA data);

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CryptCATOpen(string fileName, uint openFlags, IntPtr provider, uint publicVersion, uint encodingType);

    [DllImport("wintrust.dll")]
    private static extern IntPtr CryptCATEnumerateMember(IntPtr catalog, IntPtr previousMember);

    [DllImport("wintrust.dll")]
    private static extern bool CryptCATClose(IntPtr catalog);

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr context, IntPtr subsystem, string hashAlgorithm,
        IntPtr strongHashPolicy, uint flags);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr context, SafeFileHandle file, ref uint hashSize,
        byte[]? hash, uint flags);

    [DllImport("wintrust.dll")]
    private static extern bool CryptCATAdminReleaseContext(IntPtr context, uint flags);
}
