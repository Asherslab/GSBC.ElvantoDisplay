using MudBlazor;

namespace GSBC.ElvantoDisplay.Web.Layout;

/// <summary>MudBlazor's components (the snackbar, later dialogs and pickers) in the desk's world: lead, bone, square.</summary>
public static class Theme
{
    public static readonly MudTheme Desk = new()
    {
        PaletteDark = new PaletteDark
        {
            Primary = "#ece8df",
            PrimaryContrastText = "#101114",
            Secondary = "#a9a59b",
            Background = "#101114",
            Surface = "#191b21",
            AppbarBackground = "#191b21",
            DrawerBackground = "#191b21",
            TextPrimary = "#ece8df",
            TextSecondary = "#a9a59b",
            LinesDefault = "#2a2c33",
            Divider = "#2a2c33",
            Error = "#e0453a",
            Warning = "#d99a2b",
            Success = "#ece8df",
            Info = "#a9a59b",
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "0px" },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = ["Hanken Grotesk", "system-ui", "sans-serif"] },
        },
    };
}
