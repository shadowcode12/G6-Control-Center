using System.Text;
using System.Text.Json;
using G6ControlCenter.Diagnostics;

namespace G6ControlCenter.Tests;

public sealed class DriverInventoryTests
{
    [Fact]
    public void Loader_ReadsInventorySchemaAndBindings()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "binaries": [{ "fileName": "AcpiBridge.sys", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }],
              "bindings": [{ "serviceName": "AcpiBridge1", "imagePath": "\\SystemRoot\\System32\\drivers\\AcpiBridge1.sys", "expectedBinaryName": "AcpiBridge.sys" }]
            }
            """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var document = new DriverInventoryLoader().Load(stream);

        Assert.Equal(1, document.SchemaVersion);
        Assert.Equal("AcpiBridge1", Assert.Single(document.Bindings).ServiceName);
    }

    [Fact]
    public void Loader_RejectsUnsupportedSchemaVersion()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"schemaVersion":2}"""));

        Assert.Throws<JsonException>(() => new DriverInventoryLoader().Load(stream));
    }

    [Fact]
    public void Loader_RejectsMalformedSha256Values()
    {
        const string json = """{"schemaVersion":1,"binaries":[{"fileName":"driver.sys","sha256":"abc"}],"bindings":[]}""";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        Assert.Throws<JsonException>(() => new DriverInventoryLoader().Load(stream));
    }

    [Fact]
    public void Analyzer_FlagsBindingNameMismatchAndReportsDchuHashParity()
    {
        var document = new DriverInventoryDocument
        {
            Binaries =
            [
                new BinaryHashRecord("AcpiBridge.sys", "a"),
                new BinaryHashRecord("DCHU.dll", new string('a', 64)),
                new BinaryHashRecord("LegacyDCHU.dll", new string('A', 64))
            ],
            Bindings =
            [
                new DriverBindingRecord("AcpiBridge1", @"\SystemRoot\System32\drivers\AcpiBridge1.sys", "AcpiBridge.sys")
            ]
        };

        var findings = new DriverInventoryAnalyzer().Analyze(document);

        Assert.Contains(findings, finding => finding.Code == "binding_name_mismatch" &&
            finding.Detail.Contains("AcpiBridge1.sys", StringComparison.Ordinal) &&
            finding.Detail.Contains("AcpiBridge.sys", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Code == "binding_hash_missing");
        Assert.Contains(findings, finding => finding.Code == "dchu_hash_parity" &&
            finding.Detail.Contains("match", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Analyzer_ReportsDifferentDchuAndLegacyDchuHashes()
    {
        var document = new DriverInventoryDocument
        {
            Binaries =
            [
                new BinaryHashRecord("DCHU.dll", new string('a', 64)),
                new BinaryHashRecord("LegacyDCHU.dll", new string('b', 64))
            ]
        };

        var finding = Assert.Single(new DriverInventoryAnalyzer().Analyze(document));

        Assert.Equal("dchu_hash_parity", finding.Code);
        Assert.Equal(InventoryFindingSeverity.Warning, finding.Severity);
        Assert.Contains("differ", finding.Detail, StringComparison.OrdinalIgnoreCase);
    }
}
