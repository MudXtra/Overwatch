using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Services;

public interface IInstallationPreferenceStore
{
    ValueTask<InstallationPreferences?> LoadAsync(CancellationToken cancellationToken = default);

    ValueTask SaveAsync(InstallationPreferences preferences, CancellationToken cancellationToken = default);
}
