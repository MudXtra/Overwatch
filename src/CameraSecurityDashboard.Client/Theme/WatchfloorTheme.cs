using MudBlazor;

namespace CameraSecurityDashboard.Client.Theme;

public static class WatchfloorTheme
{
    public static MudTheme Instance { get; } = new()
    {
        PaletteDark = new PaletteDark
        {
            Background = "#090D10",
            Surface = "#11171B",
            Primary = "#4CA879",
            Secondary = "#9E6DAF",
            Warning = "#E2A342",
            Error = "#D9666F",
            TextPrimary = "#E8EDF0",
            Divider = "#36424B",
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "2px" },
    };
}
