using Microsoft.Win32;
using WallpaperDownloader.Core.Models;
using Wpf.Ui.Appearance;

namespace WallpaperDownloader.App;

public static class ThemeService
{
    private static AppThemeMode _currentMode;
    private static bool _listening;

    public static void Apply(AppThemeMode theme)
    {
        _currentMode = theme;
        if (!_listening)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _listening = true;
        }

        switch (theme)
        {
            case AppThemeMode.Light:
                ApplicationThemeManager.Apply(ApplicationTheme.Light);
                break;
            case AppThemeMode.Dark:
                ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                break;
        }
    }

    public static void Shutdown()
    {
        if (_listening)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _listening = false;
        }
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentMode == AppThemeMode.System &&
            e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
        {
            ApplicationThemeManager.ApplySystemTheme();
        }
    }
}
