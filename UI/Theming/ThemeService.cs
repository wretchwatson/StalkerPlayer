using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace StalkerPlayer.UI.Theming;

public enum AppThemeMode
{
    System,
    Dark,
    Light,
}

/// <summary>
/// Uygulama teması: Sistem (Windows tercihi) / Koyu / Açık.
/// Sistem tercihi kayıt defterinden (AppsUseLightTheme) okunur; uygulama açıkken
/// Windows teması değişirse UserPreferenceChanged ile canlı güncellenir.
/// Seçim %AppData%\StalkerPlayer\settings.json içinde saklanır.
/// </summary>
public static class ThemeService
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "StalkerPlayer", "settings.json");

    private static Window? _window;
    private static ResourceDictionary? _currentThemeDictionary;

    public static AppThemeMode Mode { get; private set; } = LoadMode();
    public static bool EffectiveIsDark { get; private set; }

    private sealed record ThemeSettings(string? AppThemeMode);

    public static void Initialize(Window mainWindow)
    {
        _window = mainWindow;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        mainWindow.SourceInitialized += (_, _) => ApplyTitleBar();
        ApplyCurrent();
    }

    public static void Shutdown()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _window = null;
    }

    public static void SetMode(AppThemeMode mode)
    {
        Mode = mode;
        SaveMode();
        ApplyCurrent();
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode != AppThemeMode.System || e.Category != UserPreferenceCategory.General)
            return;
        Application.Current?.Dispatcher.InvokeAsync(ApplyCurrent);
    }

    private static void ApplyCurrent()
    {
        EffectiveIsDark = Mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => ReadSystemPrefersDark(),
        };

        var app = Application.Current;
        if (app is null)
            return;

        if (_currentThemeDictionary is not null)
            app.Resources.MergedDictionaries.Remove(_currentThemeDictionary);

        var name = EffectiveIsDark ? "Dark" : "Light";
        _currentThemeDictionary = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/{name}.xaml", UriKind.Absolute),
        };
        app.Resources.MergedDictionaries.Add(_currentThemeDictionary);

        ApplyTitleBar();
    }

    private static bool ReadSystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // 0 = koyu (uygulamalar), 1 = acik; deger yoksa acik varsay.
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    private static AppThemeMode LoadMode()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return AppThemeMode.System;
            var saved = JsonSerializer.Deserialize<ThemeSettings>(File.ReadAllText(SettingsPath));
            return Enum.TryParse<AppThemeMode>(saved?.AppThemeMode, ignoreCase: true, out var mode)
                ? mode
                : AppThemeMode.System;
        }
        catch
        {
            return AppThemeMode.System;
        }
    }

    private static void SaveMode()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(new ThemeSettings(Mode.ToString())));
        }
        catch
        {
            // Ayar kalici olmasa da tema bu oturumda uygulanir.
        }
    }

    // ---- Baslik cubugu (DWM immersive dark mode, Win10 1903+/Win11) ----

    private const int DwmWaUseImmersiveDarkMode = 20;

    private static void ApplyTitleBar()
    {
        if (_window is null)
            return;

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var value = EffectiveIsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmWaUseImmersiveDarkMode, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
