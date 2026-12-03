using WUDriverKit.Packages;

namespace WUDriverKit.Tests;

public sealed class CatalogVerifierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public CatalogVerifierTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private const string Inf = "[Version]\nSignature=\"$WINDOWS NT$\"\nClass=System\nProvider=Test\nDriverVer=01/02/2026,1.0.0.0\nCatalogFile=test.cat\n";

    [Fact]
    public void A_package_without_any_catalog_is_unsigned()
    {
        File.WriteAllText(Path.Combine(_root, "test.inf"), Inf);

        var uncovered = CatalogVerifier.FindUncoveredFiles(_root);

        Assert.Contains("no catalog", Assert.Single(uncovered));
    }

    [Fact]
    public void A_catalog_that_is_not_validly_signed_covers_nothing()
    {
        File.WriteAllText(Path.Combine(_root, "test.inf"), Inf);
        File.WriteAllText(Path.Combine(_root, "test.cat"), "anyone can write a file called .cat");

        Assert.NotEqual(0u, CatalogVerifier.SignatureStatus(Path.Combine(_root, "test.cat")));
        Assert.Contains(CatalogVerifier.FindUncoveredFiles(_root), entry => entry.Contains("catalog signature not valid"));
    }
}
