using System.Management;

namespace G6ControlCenter.Providers.WmiPdh;

public sealed class WindowsWmiQueryExecutor : IWmiQueryExecutor
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string namespacePath, string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        try
        {
            var scope = new ManagementScope($@"\\.\{namespacePath}");
            var options = new EnumerationOptions
            {
                Rewindable = false,
                ReturnImmediately = false,
                Timeout = QueryTimeout
            };
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query), options);
            using var results = searcher.Get();
            var rows = new List<IReadOnlyDictionary<string, object?>>();

            foreach (ManagementBaseObject item in results)
            {
                using (item)
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (PropertyData property in item.Properties)
                        row[property.Name] = property.Value;
                    rows.Add(row);
                }
            }

            return rows;
        }
        catch (ManagementException ex)
        {
            var unsupported = ex.ErrorCode is ManagementStatus.InvalidClass or ManagementStatus.InvalidNamespace;
            var accessDenied = ex.ErrorCode == ManagementStatus.AccessDenied;
            throw new WmiQueryException(
                $"WMI query in {namespacePath} failed ({ex.ErrorCode}): {ex.Message}",
                unsupported,
                ex,
                accessDenied);
        }
    }
}
