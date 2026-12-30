using System.Windows;
using Microsoft.Win32;
using McrFanControl.Models;

namespace McrFanControl.Services;

public class ThemeService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private AppThemeMode _currentMode = AppThemeMode.System;
    private ResourceDictionary? _activePalette;

    public bool IsDarkActive { get; private set; }
    public event Action<bool>? ThemeChanged;

    public ThemeService()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            var val = key?.GetValue(AppsUseLightThemeValue);
            if (val is int i) return i != 0;
        }
        catch { }
        return false;
    }

    public void Apply(AppThemeMode mode)
    {
        _currentMode = mode;
        bool useDark = mode switch
        {
            AppThemeMode.Light => false,
            AppThemeMode.Dark => true,
            _ => !IsSystemLightTheme()
        };

        IsDarkActive = useDark;
        var uri = new Uri(useDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative);
        var newPalette = new ResourceDictionary { Source = uri };

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_activePalette != null)
            merged.Remove(_activePalette);

        // Insert palette BEFORE Controls.xaml so DynamicResource updates immediately
        merged.Insert(0, newPalette);
        _activePalette = newPalette;

        ThemeChanged?.Invoke(useDark);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentMode == AppThemeMode.System && e.Category == UserPreferenceCategory.General)
        {
            Application.Current?.Dispatcher.BeginInvoke(() => Apply(AppThemeMode.System));
        }
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }
}
