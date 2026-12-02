using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Scout.Core;
using Scout.Desktop;

static class SubSourceDesktopTests {
    public static void Run(MainWindow window, SettingsStore settings) {
        var key = (PasswordBox)window.FindName("SubSourceKeyEntry");
        var status = (TextBlock)window.FindName("SubSourceKeyStatus");
        void Click(string button) => ((Button)window.FindName(button)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        string? oldSubdl = settings.ReadKey(SubtitleCredentials.Subdl);
        key.Password = "isolated-subsource-key";
        Click("SubSourceSaveButton");
        Click("SubSourceSaveButton");
        typeof(MainWindow).GetMethod("LoadSettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
        if (key.Password != "" || status.Text != "Key configured" || settings.ReadKey(SubtitleCredentials.SubSource) != "isolated-subsource-key")
            throw new Exception("SubSource settings did not retain the protected key");
        Click("SubSourceRemoveButton");
        if (status.Text != "Key not configured" || settings.ReadKey(SubtitleCredentials.SubSource) != null || settings.ReadKey(SubtitleCredentials.Subdl) != oldSubdl)
            throw new Exception("SubSource removal modified an unrelated setting");
        Console.WriteLine("PASS SubSource settings save, reload and remove an independent encrypted key.");
    }
}
