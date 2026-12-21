namespace StardewMobile.AndroidShim;

/// <summary>
/// Phase 2 bridge entry point: maps Android-specific mobile StardewValley.dll calls
/// onto Microsoft.iOS (UIKit / Foundation / Documents) without touching App Store AOT binaries.
/// Exact member surface will be auto-generated/verified from ApkInspector output.
/// </summary>
public static class IosMobilePlatformBridge
{
    public static string GetDocumentsRoot() =>
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    public static string GetSavesDirectory() =>
        Path.Combine(GetDocumentsRoot(), "Saves");

    public static string GetModsDirectory() =>
        Path.Combine(GetDocumentsRoot(), "Mods");

    /// <summary>
    /// Must be RELATIVE ("Content") because MonoGame's TitleContainer.OpenStream rejects rooted paths.
    /// The host redirects TitleContainer.Location to Documents/GameData at startup.
    /// </summary>
    public static string GetGameContentDirectory() => "Content";

    public static (int Width, int Height, float Scale) GetDisplayMetrics()
    {
#if IOS
        var bounds = UIKit.UIScreen.MainScreen.Bounds;
        var scale = (float)UIKit.UIScreen.MainScreen.NativeScale;
        return ((int)(bounds.Width * scale), (int)(bounds.Height * scale), scale);
#else
        return (1920, 1080, 2.0f);
#endif
    }

    public static (int Left, int Right) GetSafeHorizontalInsets()
    {
#if IOS
        var win = UIKit.UIApplication.SharedApplication.ConnectedScenes
            .OfType<UIKit.UIWindowScene>()
            .SelectMany(s => s.Windows)
            .FirstOrDefault(w => w.IsKeyWindow);
        if (win != null)
        {
            // Match official Stardew Valley iOS MobileDisplay.iOS_SetDisplaySettings (64-72px)
            // instead of raw 3x physical safe-area pixels (~180px) which over-widens the vertical toolbar.
            var scale = (float)UIKit.UIScreen.MainScreen.NativeScale;
            int left = Math.Min((int)(win.SafeAreaInsets.Left * scale), 72);
            int right = Math.Min((int)(win.SafeAreaInsets.Right * scale), 72);
            return (left, right);
        }
#endif
        return (0, 0);
    }

    public static void VibrateShort()
    {
#if IOS
        AudioToolbox.SystemSound.Vibrate.PlaySystemSound();
#endif
    }
}
