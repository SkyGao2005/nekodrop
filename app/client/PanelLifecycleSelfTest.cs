// SPDX-License-Identifier: GPL-2.0-only
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>
/// Offline self-test for the main panel's window life (#272). The panel keeps
/// one window between clicks; when that window loses its HwndSource, WPF throws
/// "the root Visual cannot have a parent" from Window.Show(), inside the
/// WinForms message loop a tray click runs in. The panel must rebuild instead.
/// </summary>
static class PanelLifecycleSelfTest
{
    public static int Run(App app)
    {
        var failures = 0;
        void Check(bool cond, string label)
        {
            if (cond) return;
            Console.Error.WriteLine("FAIL " + label);
            failures++;
        }

        void Pump() => app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        // 1. A first click builds the window and shows it.
        Check(app.OpenPanelForTest(), "the first click opens the panel");
        var first = app.Window;
        Check(first is { IsVisible: true }, "the panel is on screen");
        Check(first!.HasShown, "the shown window is marked as shown");
        Pump();
        Check(PresentationSource.FromVisual(first) is not null, "the shown window has a source");

        // 2. A click that hides it keeps the window: the next click reuses it.
        first.Hide();
        Pump();
        Check(!first.IsVisible, "the panel hides");
        Check(app.OpenPanelForTest(), "a hidden panel opens again");
        Check(ReferenceEquals(app.Window, first), "a hidden panel keeps its window");
        Check(PresentationSource.FromVisual(first) is not null, "a hidden window keeps its source");

        // 3. The idle release closes the window; the next click builds a new one.
        app.Window!.Hide();
        Pump();
        app.ReleasePanelForTest();
        Check(app.Window is null, "the release forgets the window");
        Check(app.OpenPanelForTest(), "the panel opens after a release");
        Check(app.Window is not null && !ReferenceEquals(app.Window, first), "a released panel is rebuilt");

        // 4. The reported state: the window is still cached but its HwndSource is
        //    gone. Reusing it would throw; the click must rebuild it instead.
        var lost = app.Window!;
        var hwnd = new WindowInteropHelper(lost).Handle;
        HwndSource.FromHwnd(hwnd)?.Dispose();
        Pump();
        Check(PresentationSource.FromVisual(lost) is null, "the window really lost its source");
        var threw = false;
        try { app.OpenPanelForTest(); }
        catch (Exception e) { threw = true; Console.Error.WriteLine($"      reused a dead window: {e.GetType().Name}: {e.Message}"); }
        Check(!threw, "a click on a window without a source does not throw");
        Check(app.Window is not null && !ReferenceEquals(app.Window, lost), "the dead window is replaced");
        Check(app.Window is { IsVisible: true }, "the replacement is on screen");
        Pump();
        Check(PresentationSource.FromVisual(app.Window!) is not null, "the replacement has a source");

        // Both real Wi-Fi buttons use App.ShowWifi. Exercise their normal click
        // handlers with no service and feed the same snapshot the UI would see.
        var click = System.Windows.Controls.Button.ClickEvent;
        app.Window!.WifiButton.RaiseEvent(new RoutedEventArgs(click));
        var wifi = app.Windows.OfType<WifiWindow>().Single();
        var sample = new System.Text.Json.Nodes.JsonObject { ["rtlWifiAvailable"] = true, ["rtlWifiState"] = "idle", ["radio"] = "off" };
        wifi.Render(sample);
        Check(wifi.RtlEntry.IsVisible && !wifi.RtlPanel.IsVisible, "main window exposes the opt-in entry for a C852");
        wifi.RtlEntry.RaiseEvent(new RoutedEventArgs(click));
        Check(wifi.RtlPanel.IsVisible && wifi.RtlScan.IsEnabled, "C852 entry opens the network picker without taking the adapter");
        wifi.Close();
        var tray = new TrayMenu();
        tray.ShowAt(new Point(SystemParameters.WorkArea.Right, SystemParameters.WorkArea.Bottom));
        tray.WifiItem.RaiseEvent(new RoutedEventArgs(click));
        wifi = app.Windows.OfType<WifiWindow>().Single();
        sample["rtlWifiState"] = "connected";
        sample["rtlWifiSsid"] = "test-network";
        wifi.Render(sample);
        // Render reveals a previously collapsed ScrollViewer. Its content presenter
        // attaches the button to the visual tree during WPF's next layout pass.
        wifi.UpdateLayout();
        Pump();
        Check(wifi.IsVisible && PresentationSource.FromVisual(wifi) != null, "tray click shows the Wi-Fi window");
        Check(wifi.RtlPanel.IsVisible, "the confirmed RTL connection opens its panel without a second click");
        Check(wifi.RtlStateLabel.IsVisible && wifi.RtlStateLabel.Text.Contains("test-network", StringComparison.Ordinal),
              $"the visible connection label includes the SSID (text={wifi.RtlStateLabel.Text}, visible={wifi.RtlStateLabel.IsVisible})");
        Check(wifi.RtlRelease.IsVisible && wifi.RtlRelease.IsEnabled,
              $"the connected panel offers release (visibility={wifi.RtlRelease.Visibility}, visible={wifi.RtlRelease.IsVisible}, enabled={wifi.RtlRelease.IsEnabled})");
        Check(wifi.RtlPicker.Visibility == Visibility.Collapsed && !wifi.RtlPicker.IsVisible, "a confirmed connection hides the network picker");
        sample["rtlWifiAvailable"] = false;
        wifi.Render(sample);
        Check(!wifi.RtlEntry.IsVisible && !wifi.RtlPanel.IsVisible, "unavailable hardware cannot open the C852 panel");
        wifi.Close();
        CheckRtlReturn(Check);

        app.Window!.Hide();
        Pump();
        app.ReleasePanelForTest();
        Console.WriteLine(failures == 0 ? "panel-selftest: OK" : $"panel-selftest: {failures} failure(s)");
        return failures;
    }

    static void CheckRtlReturn(Action<bool, string> check)
    {
        JsonObject Snapshot(string phase, bool restored = false, string error = "") => new()
        {
            ["rtlWifiAvailable"] = true, ["rtlWifiState"] = phase,
            ["rtlWifiRestored"] = restored, ["rtlWifiError"] = error, ["radio"] = "off"
        };
        int reads = 0, unexpected = 0;
        WifiWindow? returning = null;
        returning = new WifiWindow(() =>
        {
            reads++;
            // The final push was lost. Only a status request returns this snapshot.
            returning!.Render(Snapshot("idle", restored: true));
        });
        returning.Show();
        returning.Render(Snapshot("restoring"));
        check(returning.RtlStateLabel.Text == L.T("wifi.rtl.restoring"), "await confirmed driver hand-back");

        var failed = new WifiWindow(() => unexpected++);
        failed.Render(Snapshot("restoring"));
        failed.Render(Snapshot("error", error: "restore_failed"));
        check(failed.RtlStateLabel.Text == L.T("wifi.rtl.restoreError") && failed.RtlRelease.Visibility == Visibility.Visible,
              "failed hand-back retains its retry action");
        var disconnected = new WifiWindow(() => unexpected++);
        disconnected.Render(Snapshot("restoring"));
        disconnected.OnServiceConnection(false);
        var closed = new WifiWindow(() => unexpected++);
        closed.Show();
        closed.Render(Snapshot("restoring"));
        closed.Close();

        // Pump the dispatcher for two production timer periods to verify both the
        // recovery read and that no terminal, disconnected or closed window polls.
        var frame = new DispatcherFrame();
        var deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        deadline.Tick += (_, _) => frame.Continue = false;
        deadline.Start();
        Dispatcher.PushFrame(frame);
        deadline.Stop();
        check(reads == 1 && returning.RtlStateLabel.Text == L.T("wifi.rtl.restored"),
              "a fresh service reply replaces a stale returning label and stops further polls");
        check(unexpected == 0 && disconnected.RtlStateLabel.Text == L.T("status.connecting"),
              "a failed return, lost pipe and closed panel stop polling without reporting success");
        returning.Close();
        failed.Close();
        disconnected.Close();
    }
}
