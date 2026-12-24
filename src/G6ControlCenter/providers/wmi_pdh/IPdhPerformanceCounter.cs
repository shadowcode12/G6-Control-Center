using G6ControlCenter.Core.Models;

namespace G6ControlCenter.Providers.WmiPdh;

public interface IPdhPerformanceCounter : IDisposable
{
    TelemetryReading Read();
}
