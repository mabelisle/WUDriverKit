using WUDriverKit.Library;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

/// <summary>The Windows product a library targets: derived from the saved build and installation type, never asked.</summary>
public sealed class WindowsTargetTests
{
    [Theory]
    [InlineData("26200", "25H2", "Client", "Win11", "Windows 11")]
    [InlineData("22000", "21H2", "Client", "Win11", "Windows 11")]
    [InlineData("21999", "21H2", "Client", "Win10", "Windows 10")]
    [InlineData("19045", "22H2", "Client", "Win10", "Windows 10")]
    [InlineData("", "24H2", "Client", "Win11", "Windows 11")]
    [InlineData("20348", "21H2", "Server", "Server2022", "Windows Server 2022")]
    [InlineData("26100", "24H2", "Server", "Server2025", "Windows Server 2025")]
    [InlineData("17763", "1809", "Server", "Server2019", "Windows Server 2019")]
    [InlineData("14393", "1607", "Server", "Server", "Windows Server")]
    [InlineData("26100", "24H2", "", "Win11", "Windows 11")]   // a library saved before the installation type was recorded
    [InlineData("20348", "21H2", "", "Server2022", "Windows Server 2022")]   // build 20348 exists only as Server 2022 (the Edge Gateway 5200 library, scanned before the type was recorded)
    public void Product_comes_from_build_and_installation_type(string build, string release, string type, string product, string label)
    {
        var target = WindowsTarget.For(build, release, type);
        Assert.Equal(product, target.Product);
        Assert.Equal(label, target.Label);
        Assert.Equal($"{label} {release}", target.Description);
    }

    [Fact]
    public void Library_folder_name_carries_the_product()
    {
        var server = new LibraryInfo { Manufacturer = "HP", Model = "ProLiant DL380", WindowsBuild = "20348", WindowsRelease = "21H2", InstallationType = "Server" };
        Assert.Equal("HP-ProLiant-DL380-Server2022-21H2", LibraryStore.FolderNameFor(server));
        var win10 = new LibraryInfo { Manufacturer = "Dell", Model = "Latitude 3420", WindowsBuild = "19045", WindowsRelease = "22H2", InstallationType = "Client" };
        Assert.Equal("Dell-Latitude-3420-Win10-22H2", LibraryStore.FolderNameFor(win10));
        var win11 = new LibraryInfo { Manufacturer = "Dell", Model = "Latitude 3450", WindowsBuild = "26100", WindowsRelease = "24H2" };
        Assert.Equal("Dell-Latitude-3450-Win11-24H2", LibraryStore.FolderNameFor(win11));
    }

    /// <summary>
    /// The search word is the library's release and the one before it, whatever the product (the user's rule, 2026-09-23,
    /// after product words cost the Edge Gateway 5200 its chipset drivers: "PCI\VEN_8086&DEV_1911 21H2" finds the very
    /// version installed there). An entry tagged "24H2 and later" covers 25H2 without containing the word.
    /// </summary>
    [Fact]
    public void Catalog_words_are_the_release_and_the_one_before_whatever_the_product()
    {
        Assert.Equal(["25H2", "24H2"], WindowsTarget.For("26200", "25H2", "Client").CatalogWords);
        Assert.Equal(["22H2", "21H2"], WindowsTarget.For("19045", "22H2", "Client").CatalogWords);
        Assert.Equal(["21H2"], WindowsTarget.For("20348", "21H2", "Server").CatalogWords);
        Assert.Equal(["24H2", "23H2"], WindowsTarget.For("26100", "24H2", "Server").CatalogWords);
        Assert.Equal(["1809"], WindowsTarget.For("17763", "1809", "Server").CatalogWords);
    }

    /// <summary>
    /// Only the release number in a tag matters: an entry tagged "version 25H2 and later" is not for a 24H2 library, and
    /// nothing else is a reason to drop an entry. Client, Server and Windows 10 tags all apply (the user's rule, 2026-09-23:
    /// Server 2022 runs the Windows 10/11 21H2 drivers, and product matching hid them). An unrecognised column drops nothing.
    /// </summary>
    [Theory]
    [InlineData("26100", "24H2", "Client", "Windows 11 Client, version 24H2 and later, Servicing Drivers", true)]
    [InlineData("26100", "24H2", "Client", "Windows 11 Client, version 22H2 and later, Servicing Drivers, Windows 11 Client S, version 22H2 and later", true)]
    [InlineData("26100", "24H2", "Client", "Windows 11 Client, version 25H2 and later, Servicing Drivers", false)]
    [InlineData("26100", "24H2", "Client", "Windows 11 Client, version 25H2 and later, Windows 11 Client, version 22H2 and later", true)]   // one tag covers it
    [InlineData("26100", "24H2", "Client", "Windows 10, Vibranium and later, Servicing Drivers", true)]
    [InlineData("26100", "24H2", "Client", "Windows Server 2019 and later, Servicing Drivers", true)]
    [InlineData("26100", "24H2", "Client", "", true)]
    [InlineData("19045", "22H2", "Client", "Windows 10, Vibranium and later, Servicing Drivers", true)]
    [InlineData("19045", "22H2", "Client", "Windows - Client, version 21H2 and later, Servicing Drivers", true)]
    [InlineData("19045", "22H2", "Client", "Windows 11 Client, version 24H2 and later, Servicing Drivers", false)]
    [InlineData("20348", "21H2", "Server", "Windows - Client, version 21H2 and later, Servicing Drivers", true)]
    [InlineData("20348", "21H2", "Server", "Windows 10, version 1809 and later, Servicing Drivers", true)]
    [InlineData("20348", "21H2", "Server", "Windows 10 Creators Update and Later Servicing Drivers", true)]
    [InlineData("20348", "21H2", "Server", "Windows Server 2019 and later, Servicing Drivers", true)]
    [InlineData("20348", "21H2", "Server", "Windows 11 Client, version 22H2 and later, Servicing Drivers", false)]
    // The Server label carries a release too (2026-10-08, I225-IT): "Windows - Server, version 21H2" is Server 2022.
    [InlineData("20348", "21H2", "Server", "Windows - Server, version 21H2 and later, Servicing Drivers", true)]
    [InlineData("20348", "21H2", "Server", "Windows - Server, version 24H2 and later, Servicing Drivers", false)]
    public void An_entry_applies_unless_its_release_tag_is_newer_than_the_library(string build, string release, string type, string products, bool applies) =>
        Assert.Equal(applies, WindowsTarget.For(build, release, type).Applies(products));

    [Theory]
    [InlineData("Windows - Server, version 21H2 and later, Servicing Drivers", true)]
    [InlineData("Windows Server 2019 and later, Servicing Drivers", true)]
    [InlineData("Windows 10, Vibranium and later, Servicing Drivers, Windows Server 2016 and Later Servicing Drivers", true)]
    [InlineData("Windows - Client, version 21H2 and later, Servicing Drivers", false)]
    [InlineData("Windows 11 Client, version 24H2 and later, Upgrade & Servicing Drivers", false)]
    public void An_entry_published_for_a_server_says_so_in_its_products(string products, bool server) =>
        Assert.Equal(server, WindowsTarget.IsServerEntry(products));

    /// <summary>
    /// Whether Windows on the library's machine would use an INF models section with this decoration
    /// (NT[arch][.major[.minor[.productType[.suiteMask[.build]]]]]). Measured 2026-10-08: the I225-IT's e2fn.inf 2.1.5.x
    /// lists the device under NTamd64.10.0...22000 and NTamd64.10.0.1..22000 only, so it cannot install on Server 2022
    /// (20348); e2f.inf 1.1.4.45 lists it under NTamd64.10.0...17763 and can.
    /// </summary>
    [Theory]
    [InlineData("20348", "Server", "NTamd64.10.0...22000", false)]
    [InlineData("20348", "Server", "NTamd64.10.0.1..22000", false)]
    [InlineData("20348", "Server", "NTamd64.10.0...17763", true)]
    [InlineData("20348", "Server", "NTamd64.10.0.1..17763", false)]   // workstation only
    [InlineData("20348", "Server", "NTamd64.10.0.3", true)]
    [InlineData("26100", "Server", "NTamd64.10.0...22000", true)]
    [InlineData("22621", "Client", "NTamd64.10.0.1..22000", true)]
    [InlineData("22621", "Client", "NTamd64.10.0.3", false)]
    [InlineData("26200", "Client", "NTamd64", true)]
    [InlineData("26200", "Client", "ntamd64.6.3", true)]
    [InlineData("26200", "Client", "NTx86", false)]
    [InlineData("26200", "Client", "NTarm64.10.0...22000", false)]
    // Product types are also written in hex (seen in this PC's driver store, 2026-10-08).
    [InlineData("20348", "Server", "NTamd64...0x0000003", true)]
    [InlineData("20348", "Server", "NTamd64...0x01", false)]
    [InlineData("20348", "Server", "NTamd64.6.0.0x01", false)]
    [InlineData("26200", "Client", "NTamd64...0x01", true)]
    [InlineData("26200", "Client", "NTamd64...1", true)]
    [InlineData("20348", "Server", "NTamd64...1", false)]
    [InlineData("26200", "Client", "", true)]                         // undecorated: no grounds to refuse
    [InlineData("26200", "Client", "Something", true)]                // unrecognised: no grounds to refuse
    public void An_inf_section_decoration_installs_on_the_library_only_when_its_build_and_edition_fit(string build, string type, string decoration, bool installs) =>
        Assert.Equal(installs, WindowsTarget.For(build, "", type).InstallsUnder(decoration));

    /// <summary>
    /// The service is always asked as a client PC of the library's build: asked as a Server, the Edge Gateway 5200 got 5 of
    /// its 24 drivers (measured 2026-09-23), the rest being published for Windows 10/11 only. The build and branch stay real.
    /// </summary>
    [Fact]
    public void Fe3_attributes_are_a_client_pc_of_the_library_build()
    {
        var server = Fe3DeviceAttributes.For(new LibraryInfo { WindowsBuild = "20348", WindowsRelease = "21H2", InstallationType = "Server", Edition = "ServerStandard" }).ToAttributeString();
        Assert.Contains("OSVersion=10.0.20348.1", server);
        Assert.Contains("CurrentBranch=fe_release", server);
        Assert.Contains("InstallationType=Client", server);
        Assert.Contains("DeviceFamily=Windows.Desktop", server);
        Assert.Contains("OSSkuId=48", server);

        var win10 = Fe3DeviceAttributes.For(new LibraryInfo { WindowsBuild = "19045", WindowsRelease = "22H2", InstallationType = "Client", Edition = "Enterprise" }).ToAttributeString();
        Assert.Contains("OSVersion=10.0.19045.1", win10);
        Assert.Contains("CurrentBranch=vb_release", win10);
        Assert.Contains("OSSkuId=4", win10);

        var win11 = Fe3DeviceAttributes.For(new LibraryInfo { WindowsBuild = "26100", WindowsRelease = "24H2" }).ToAttributeString();
        Assert.Contains("CurrentBranch=ge_release", win11);
        Assert.Contains("OSSkuId=48", win11);   // edition unknown: Professional, as before
    }
}
