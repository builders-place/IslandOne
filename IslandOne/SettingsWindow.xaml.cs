using System.Windows;

namespace IslandOne;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();

        var settings = App.Settings;
        StartToggle.IsChecked = AppLauncher.GetRunAtStartup();
        DropToggle.IsChecked = settings.DropZone;
        ChargeToggle.IsChecked = settings.ChargingAlerts;
        CallToggle.IsChecked = settings.CallDetection;
        SensorsToggle.IsChecked = settings.HardwareSensors;
        UpdateSensorStatus();
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        bool on = StartToggle.IsChecked == true;
        AppLauncher.SetRunAtStartup(on);
        App.Settings.StartWithWindows = on;
        App.Settings.Save();
    }

    private void Drop_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.DropZone = DropToggle.IsChecked == true;
        App.Settings.Save();
    }

    private void Charge_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.ChargingAlerts = ChargeToggle.IsChecked == true;
        App.Settings.Save();
    }

    private void Call_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.CallDetection = CallToggle.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>
    /// The only setting that needs administrator permission. Turning it on asks first, then restarts
    /// Island One so Windows can show its permission prompt. Saying no leaves everything as it was.
    /// </summary>
    private void Sensors_Click(object sender, RoutedEventArgs e)
    {
        bool wantOn = SensorsToggle.IsChecked == true;

        if (!wantOn)
        {
            App.Settings.HardwareSensors = false;
            App.Settings.Save();
            UpdateSensorStatus();
            return;
        }

        if (AppLauncher.IsElevated)
        {
            App.Settings.HardwareSensors = true;
            App.Settings.Save();
            UpdateSensorStatus();
            return;
        }

        var answer = MessageBox.Show(this,
            "Hardware sensors need administrator permission.\n\n" +
            "Island One will restart and Windows will ask you to allow it. " +
            "If you choose No, nothing changes and everything else keeps working.",
            "Turn on hardware sensors",
            MessageBoxButton.OKCancel, MessageBoxImage.Information);

        if (answer != MessageBoxResult.OK)
        {
            SensorsToggle.IsChecked = false;
            return;
        }

        // save first so the restarted (elevated) copy already knows the add-on is on
        App.Settings.HardwareSensors = true;
        App.Settings.Save();

        if (!AppLauncher.TryRestartElevated())
        {
            // permission prompt declined: put everything back
            App.Settings.HardwareSensors = false;
            App.Settings.Save();
            SensorsToggle.IsChecked = false;
            UpdateSensorStatus();
            MessageBox.Show(this,
                "Permission was not granted, so hardware sensors stay off. Island One keeps working normally.",
                "Hardware sensors", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void UpdateSensorStatus()
    {
        if (App.Settings.HardwareSensors)
        {
            SensorStatusText.Text = AppLauncher.IsElevated
                ? "On. Reading temperature and fan speed."
                : "On, but waiting for permission. Open the System tab and click the hint under the CPU ring.";
        }
        else
        {
            SensorStatusText.Text = "Off. Island One is running without administrator permission.";
        }
    }
}
