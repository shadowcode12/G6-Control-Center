using System.IO;
using System.Text.Json;
using G6ControlCenter.Core.Config;

namespace G6ControlCenter.Diagnostics;

public sealed record BinaryHashRecord(string FileName, string? Sha256);

public sealed record DriverBindingRecord(string ServiceName, string ImagePath, string? ExpectedBinaryName = null);

public sealed record DriverInventoryDocument
{
    public int SchemaVersion { get; init; } = 1;
    public List<BinaryHashRecord> Binaries { get; init; } = [];
    public List<DriverBindingRecord> Bindings { get; init; } = [];
}

public sealed class DriverInventoryLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public DriverInventoryDocument Load(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var parsed = JsonDocument.Parse(input);
        if (parsed.RootElement.ValueKind != JsonValueKind.Object ||
            !parsed.RootElement.TryGetProperty("schemaVersion", out _) ||
            !parsed.RootElement.TryGetProperty("binaries", out _) ||
            !parsed.RootElement.TryGetProperty("bindings", out _))
        {
            throw new JsonException("Driver inventory requires schemaVersion, binaries, and bindings.");
        }

        var document = JsonSerializer.Deserialize<DriverInventoryDocument>(parsed.RootElement, JsonOptions)
            ?? throw new JsonException("Driver inventory document is empty.");
        if (document.SchemaVersion != 1)
            throw new JsonException($"Unsupported driver inventory schema version {document.SchemaVersion}.");
        if (document.Binaries is null || document.Bindings is null)
            throw new JsonException("Driver inventory binaries and bindings must be arrays.");

        if (document.Binaries.Any(binary =>
                binary is null ||
                string.IsNullOrWhiteSpace(binary.FileName) ||
                (binary.Sha256 is not null && !DriverInventoryValidation.IsSha256(binary.Sha256))))
        {
            throw new JsonException("Binary entries require a file name and an optional 64-character hexadecimal SHA-256.");
        }

        if (document.Bindings.Any(binding =>
                binding is null ||
                string.IsNullOrWhiteSpace(binding.ServiceName) ||
                string.IsNullOrWhiteSpace(binding.ImagePath)))
        {
            throw new JsonException("Driver bindings require both a service name and image path.");
        }

        return document;
    }
}

public enum InventoryFindingSeverity
{
    Info,
    Warning,
    Error
}

public sealed record InventoryFinding(
    InventoryFindingSeverity Severity,
    string Code,
    string Detail);

public sealed class DriverInventoryAnalyzer
{
    public IReadOnlyList<InventoryFinding> Analyze(DriverInventoryDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var findings = new List<InventoryFinding>();

        foreach (var binding in document.Bindings)
        {
            var boundName = FileName(binding.ImagePath);
            if (!document.Binaries.Any(binary =>
                    string.Equals(FileName(binary.FileName), boundName, StringComparison.OrdinalIgnoreCase)))
            {
                findings.Add(new InventoryFinding(
                    InventoryFindingSeverity.Warning,
                    "binding_hash_missing",
                    $"{binding.ServiceName} binds to {boundName}, but that file has no hash entry in the inventory."));
            }

            if (!string.IsNullOrWhiteSpace(binding.ExpectedBinaryName) &&
                !string.Equals(boundName, FileName(binding.ExpectedBinaryName), StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new InventoryFinding(
                    InventoryFindingSeverity.Warning,
                    "binding_name_mismatch",
                    $"{binding.ServiceName} binds to {boundName}; expected {FileName(binding.ExpectedBinaryName)}."));
            }
        }

        var dchu = FindBinary(document, "DCHU");
        var legacyDchu = FindBinary(document, "LegacyDCHU");
        if (dchu is null ||
            legacyDchu is null ||
            !DriverInventoryValidation.IsSha256(dchu.Sha256) ||
            !DriverInventoryValidation.IsSha256(legacyDchu.Sha256))
        {
            findings.Add(new InventoryFinding(
                InventoryFindingSeverity.Info,
                "dchu_hash_parity_unknown",
                "DCHU/LegacyDCHU hash parity cannot be determined until both hashes are present."));
        }
        else
        {
            var match = string.Equals(dchu.Sha256, legacyDchu.Sha256, StringComparison.OrdinalIgnoreCase);
            findings.Add(new InventoryFinding(
                match ? InventoryFindingSeverity.Info : InventoryFindingSeverity.Warning,
                "dchu_hash_parity",
                match ? "DCHU and LegacyDCHU SHA-256 hashes match." : "DCHU and LegacyDCHU SHA-256 hashes differ."));
        }

        return findings;
    }

    private static BinaryHashRecord? FindBinary(DriverInventoryDocument document, string stem) =>
        document.Binaries.FirstOrDefault(binary =>
            string.Equals(Path.GetFileNameWithoutExtension(FileName(binary.FileName)), stem, StringComparison.OrdinalIgnoreCase));

    private static string FileName(string path) =>
        path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
}

internal static class DriverInventoryValidation
{
    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
}
