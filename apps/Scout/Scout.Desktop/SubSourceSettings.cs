using System.Windows;
using Scout.Core;

namespace Scout.Desktop;

public partial class MainWindow {
    private void RefreshSubSourceStatus() {
        if (SubSourceKeyStatus is null) return;
        try {
            SubSourceKeyStatus.Text = string.IsNullOrEmpty(settingsStore.ReadKey(SubtitleCredentials.SubSource))
                ? "Key not configured" : "Key configured";
        } catch (Exception) {
            SubSourceKeyStatus.Text = "Could not unlock the saved key. Enter a replacement.";
        }
    }

    private void SaveSubSourceCredential() {
        SubtitleCredentials.SaveSubSource(settingsStore, SubSourceKeyEntry.Password);
        SubSourceKeyEntry.Clear();
        RefreshSubSourceStatus();
    }

    private void SaveSubSourceKey(object sender, RoutedEventArgs args) {
        if (operation != null) return;
        try {
            SaveSubSourceCredential();
            SettingsStatus.Text = "SubSource: " + SubSourceKeyStatus.Text + ".";
        } catch (Exception ex) { Error(ex); }
    }

    private void RemoveSubSourceKey(object sender, RoutedEventArgs args) {
        if (operation != null) return;
        try {
            settingsStore.SetKey(SubtitleCredentials.SubSource, null);
            SubSourceKeyEntry.Clear();
            RefreshSubSourceStatus();
            SettingsStatus.Text = "SubSource key removed.";
        } catch (Exception ex) { Error(ex); }
    }
}
