namespace CameraSecurityDashboard.Application.Configuration;

/// <summary>How the server composes its camera, media and alarm surfaces for this process.</summary>
public enum DashboardMode
{
    /// <summary>Real Home Assistant integration with the configured cameras and sirens.</summary>
    Live,

    /// <summary>Sample cameras and a sample siren only; no command can reach Home Assistant.</summary>
    Demo,

    /// <summary>Demo was explicitly exited but nothing is configured yet: no cameras and no sirens.</summary>
    Setup,
}

/// <summary>
/// Decides the startup mode from durable evidence only. Home Assistant reachability and Supervisor token presence are
/// not inputs: an outage or a missing token on a configured install must never make it look fresh.
/// </summary>
public static class DashboardModeDecision
{
    /// <param name="savedConfigurationRevision">
    /// The durable configuration revision, or <c>null</c> when no durable row exists. Any existing row keeps the
    /// install live: only live boots create the row, and pre-demo builds seeded it at revision 0 on every boot, so
    /// even an unsaved revision 0 proves this install ran live before. The demo-exit marker can therefore never
    /// demote a durable row.
    /// </param>
    /// <param name="hasLegacyCameraOptions">Whether any legacy camera option (a Ring stream entity) is configured.</param>
    /// <param name="demoExitRecorded">Whether a durable demo-exit marker was recorded on this installation.</param>
    public static DashboardMode Decide(long? savedConfigurationRevision, bool hasLegacyCameraOptions, bool demoExitRecorded)
    {
        if (savedConfigurationRevision is not null || hasLegacyCameraOptions)
        {
            return DashboardMode.Live;
        }

        return demoExitRecorded ? DashboardMode.Setup : DashboardMode.Demo;
    }
}
