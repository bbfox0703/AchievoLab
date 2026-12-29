using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using CommonUtilities;

namespace RunGame
{
    public partial class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
            ApplicationInitializationHelper.InitializeLogging("RunGame");
            ExceptionHandlingHelper.RegisterGlobalExceptionHandlers();
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var theme = LoadThemePreference() ?? ThemeManagementService.GetSystemTheme();
            RequestedThemeVariant = theme;

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.MainWindow = new MainWindow(Program.GameId);
            }

            base.OnFrameworkInitializationCompleted();
        }

        private static ThemeVariant? LoadThemePreference()
        {
            var settingsService = new ApplicationSettingsService();
            if (settingsService.TryGetString("AppTheme", out var savedTheme) && savedTheme != null)
            {
                return savedTheme switch
                {
                    "Dark" => ThemeVariant.Dark,
                    "Light" => ThemeVariant.Light,
                    _ => ThemeVariant.Default
                };
            }
            return null;
        }
    }
}
