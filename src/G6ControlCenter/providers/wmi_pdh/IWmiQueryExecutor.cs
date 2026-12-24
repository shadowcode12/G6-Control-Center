namespace G6ControlCenter.Providers.WmiPdh;

public interface IWmiQueryExecutor
{
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string namespacePath, string query);
}

public sealed class WmiQueryException(string message, bool isUnsupported, Exception innerException)
    : Exception(message, innerException)
{
    public bool IsUnsupported { get; } = isUnsupported;
}
