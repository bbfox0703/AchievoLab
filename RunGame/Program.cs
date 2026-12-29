using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using CommonUtilities;
using RunGame.Services;

namespace RunGame;

internal sealed partial class Program
{
    /// <summary>
    /// Gets the AppID given on the command line. Set before Avalonia starts.
    /// </summary>
    internal static long GameId { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            // Settled before Avalonia is built: shutting it down again while it is still starting
            // makes its main loop throw, which looked like a crash.
            if (!TryGetGameId(args, out long gameId))
            {
                return 1;
            }

            // Only one instance per game. Scope to the current session (Local\) so a different
            // user / session cannot squat the name and lock the legitimate user out.
            using var instanceMutex = new Mutex(true, $"Local\\RunGame_AppId_{gameId}", out bool createdNew);
            if (!createdNew)
            {
                ShowNativeMessageBox(
                    $"RunGame is already running for this game (AppID: {gameId}).\n\n" +
                    "Only one instance of RunGame can run per game at a time.\n\n" +
                    "Please use the existing RunGame window or close it before starting a new one.",
                    "RunGame - Already Running",
                    MessageBoxIcon.Information);
                return 1;
            }

            try
            {
                GameId = gameId;
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
                return 0;
            }
            finally
            {
                instanceMutex.ReleaseMutex();
            }
        }
        catch (Exception ex)
        {
            // Native AOT stack traces are gutted, and this runs before Serilog and the
            // global exception handlers come online (those register inside App.Initialize,
            // after XAML load). A crash here is our only signal for bootstrap failures.
            ExceptionHandlingHelper.WriteStartupCrashLog("RunGame", ex);
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static bool TryGetGameId(string[] args, out long gameId)
    {
        gameId = 0;
        if (args.Length == 0)
        {
            ShowNativeMessageBox(
                "This application cannot be run directly.\n\n" +
                "RunGame is a companion application that must be launched from AnSAM " +
                "(the main game library interface) by double-clicking a game.\n\n" +
                "Please launch AnSAM instead to manage your Steam achievements and statistics.",
                "RunGame - Invalid Launch Method",
                MessageBoxIcon.Warning);
            return false;
        }

        if (!AppIdArgument.TryParse(args[0], out gameId))
        {
            ShowNativeMessageBox(
                $"Invalid game ID parameter: \"{args[0]}\"\n\n" +
                "RunGame requires a valid Steam AppID as a command line parameter.\n\n" +
                "This application is designed to be launched from AnSAM. " +
                "Please use AnSAM to open games instead of running RunGame directly.",
                "RunGame - Invalid Parameter",
                MessageBoxIcon.Error);
            return false;
        }

        return true;
    }

    private enum MessageBoxIcon : uint
    {
        Error = 0x00000010,
        Warning = 0x00000030,
        Information = 0x00000040
    }

    private static void ShowNativeMessageBox(string message, string title, MessageBoxIcon icon)
    {
        // MB_OK = 0x00000000, MB_TOPMOST = 0x00040000, MB_SETFOREGROUND = 0x00010000
        uint flags = 0x00000000 | (uint)icon | 0x00040000 | 0x00010000;
        _ = MessageBox(IntPtr.Zero, message, title, flags);
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, EntryPoint = "MessageBoxW")]
    private static partial int MessageBox(IntPtr hWnd, string lpText, string lpCaption, uint uType);
}
