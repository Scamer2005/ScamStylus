using ScamStylus.Core.Models;
using ScamStylus.Core.Protocol;

namespace ScamStylus.Host.Windows.Input;

public interface IPenInputInjector : IDisposable
{
    bool IsInitialized { get; }
    bool IsElevatedWarningActive { get; }
    string BackendName { get; }
    bool Initialize();
    void InjectSample(in StylusPacket packet, MonitorInfo monitor, DisplayRotation rotation);
    void ReleasePenIfActive();
}
