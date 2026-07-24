using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Desktop;

public partial class InstallationReportWindow : Window
{
    private readonly string _reportPath;

    public InstallationReportWindow(ContentImportResult result, string? displayName = null)
    {
        InitializeComponent();
        _reportPath = result.InstallationReportPath;
        Populate(
            displayName ?? result.PackageName,
            result.Success,
            result.Message,
            result.Summary,
            result.RestartRequired,
            result.Restarted,
            result.InstalledFiles,
            result.DetectedMaps,
            result.DetectedPlugins,
            result.BuiltArtifacts,
            result.ConfigurationChanges,
            result.PostInstallInstructions,
            result.Steps,
            result.PackageType,
            result.PackageVersion);
    }

    public InstallationReportWindow(ContentStoreInstallResult result, string displayName)
    {
        InitializeComponent();
        _reportPath = result.InstallationReportPath;
        Populate(
            displayName,
            result.Success,
            result.Message,
            result.Message,
            result.RestartRequired,
            result.Restarted,
            result.InstalledFiles,
            result.InstalledMaps,
            result.InstalledPlugins,
            result.BuiltArtifacts,
            result.ConfigurationChanges,
            result.PostInstallInstructions,
            result.Steps,
            result.PackageType,
            string.Empty);
    }

    private void Populate(
        string displayName,
        bool success,
        string message,
        string summary,
        bool restartRequired,
        bool restarted,
        IReadOnlyCollection<string> installedFiles,
        IReadOnlyCollection<string> maps,
        IReadOnlyCollection<string> plugins,
        IReadOnlyCollection<string> builtArtifacts,
        IReadOnlyCollection<string> configurationChanges,
        IReadOnlyCollection<string> instructions,
        IReadOnlyCollection<InstallationStepModel> steps,
        string packageType,
        string version)
    {
        var safeName = string.IsNullOrWhiteSpace(displayName) ? "Package" : displayName.Trim();
        Title = $"{safeName} - Installation Report";
        ReportTitleText.Text = safeName;
        ReportSubtitleText.Text = string.Join("  •  ", new[]
        {
            string.IsNullOrWhiteSpace(packageType) ? "Automatically classified package" : packageType,
            string.IsNullOrWhiteSpace(version) ? null : $"Version {version}",
            steps.Count == 0 ? null : $"{steps.Count} logged step(s)"
        }.Where(x => !string.IsNullOrWhiteSpace(x)));

        ResultBadgeText.Text = success ? "INSTALLATION COMPLETED" : "INSTALLATION PROBLEM";
        ResultBadge.Background = new SolidColorBrush(success
            ? Color.FromRgb(41, 67, 45)
            : Color.FromRgb(80, 36, 36));
        ResultBadge.BorderBrush = new SolidColorBrush(success
            ? Color.FromRgb(136, 198, 106)
            : Color.FromRgb(199, 92, 92));
        ResultBadge.BorderThickness = new Thickness(1);
        ResultBadgeText.Foreground = new SolidColorBrush(success
            ? Color.FromRgb(180, 235, 154)
            : Color.FromRgb(255, 178, 178));

        SummaryText.Text = string.IsNullOrWhiteSpace(summary) ? message : summary;
        DetailCountsText.Text =
            $"{installedFiles.Count} installed file(s)  •  {maps.Count} map(s)  •  " +
            $"{plugins.Count} plugin(s)  •  {builtArtifacts.Count} compiled artifact(s)  •  " +
            $"{configurationChanges.Count} configuration change(s)";
        RestartText.Text = restarted
            ? "The TF2 server was restarted to activate this installation."
            : restartRequired
                ? "A TF2 server restart is still required before every installed component is active."
                : "No server restart is required.";

        ResultMessageBox.Text = string.IsNullOrWhiteSpace(message)
            ? (success ? "The installation completed successfully." : "The installation did not complete.")
            : message;
        InstalledFilesBox.Text = FormatList(installedFiles, "No files were committed to the server.");
        MapsBox.Text = FormatList(maps, "No maps were detected.");
        PluginsBox.Text = FormatList(
            plugins.Concat(builtArtifacts).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            "No plugins or compiled artifacts were detected.");
        ConfigurationBox.Text = FormatList(configurationChanges, "No automatic configuration changes were required.");
        InstructionsBox.Text = FormatInstructions(instructions, success);
        StepsList.ItemsSource = steps
            .OrderBy(x => x.Order)
            .Select(x => new StepRow(x))
            .ToList();

        ReportPathText.Text = string.IsNullOrWhiteSpace(_reportPath)
            ? "A disk report path was not returned by the service. The detailed steps above are still available."
            : $"Full report: {_reportPath}";
        OpenReportButton.IsEnabled = File.Exists(_reportPath);
        OpenFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(_reportPath) &&
                                     Directory.Exists(Path.GetDirectoryName(_reportPath));
    }

    private static string FormatList(IEnumerable<string> values, string emptyText)
    {
        var items = values
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return items.Count == 0 ? emptyText : string.Join(Environment.NewLine, items.Select(x => $"• {x}"));
    }

    private static string FormatInstructions(IEnumerable<string> instructions, bool success)
    {
        var items = instructions
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (items.Count > 0)
            return string.Join(Environment.NewLine + Environment.NewLine, items.Select((x, i) => $"{i + 1}. {x}"));

        return success
            ? "No additional manual steps were supplied by the package. Maps are already available in Forrest's selectable map lists, and installed plugins are in their server runtime folders."
            : "Review the Detailed Log tab. It identifies the phase that failed, the action Forrest attempted, and any rollback performed. Correct the reported prerequisite or package problem, then run the installation again.";
    }

    private void OpenReportButton_Click(object sender, RoutedEventArgs e) => OpenPath(_reportPath);

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = Path.GetDirectoryName(_reportPath);
        if (!string.IsNullOrWhiteSpace(folder))
            OpenPath(folder);
    }

    private static void OpenPath(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                MessageBox.Show("The saved installation report location is no longer available.", "Report Not Found", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Could Not Open Installation Report", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class StepRow
    {
        public int Order { get; }
        public string TimeText { get; }
        public string Phase { get; }
        public string Status { get; }
        public string Message { get; }
        public string Details { get; }

        public StepRow(InstallationStepModel step)
        {
            Order = step.Order;
            TimeText = step.Timestamp.ToLocalTime().ToString("HH:mm:ss");
            Phase = step.Phase;
            Status = step.Status;
            Message = step.Message;
            Details = step.Details;
        }
    }
}
