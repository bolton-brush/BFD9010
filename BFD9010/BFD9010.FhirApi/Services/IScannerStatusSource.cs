// Common status surface of the scanner services, used by the GUI status window.
namespace BFD9010.FhirApi.Services;

/// <summary>Status reporting shared by all scanner services (Vidar, Ortho Insight 3D).</summary>
public interface IScannerStatusSource
{
    ScannerStatus CurrentStatus { get; }

    event Action<ScannerStatus, string?>? StatusChanged;
}
