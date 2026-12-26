using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using ImageMagick;
using Microsoft.Win32;

namespace HonourSaver;

public partial class MainWindow : Window
{
    const string DefaultFolder = @"%LOCALAPPDATA%\Larian Studios\Baldur's Gate 3\PlayerProfiles\Public";
    static readonly string Backups = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HonourSaver", "Backups");

    List<SaveStore> stores = [];

    public MainWindow()
    {
        InitializeComponent();
        pathText.Text = DefaultFolder;
    }

    async void Window_Loaded(object sender, RoutedEventArgs e) => await LoadRuns();

    async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadRuns();

    async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select the folder that contains profile8.lsf" };
        if (dialog.ShowDialog(this) != true) { return; }
        pathText.Text = dialog.FolderName;
        await LoadRuns();
    }

    async Task LoadRuns()
    {
        var folder = Environment.ExpandEnvironmentVariables(pathText.Text.Trim());
        if (File.Exists(Path.Combine(folder, "Public", "profile8.lsf"))) { folder = Path.Combine(folder, "Public"); }
        if (!File.Exists(Path.Combine(folder, "profile8.lsf")))
        {
            runList.ItemsSource = null;
            status.Text = "There is no profile8.lsf in this folder.";
            return;
        }

        root.IsEnabled = false;
        status.Text = "Reading saves...";
        try
        {
            // a copied profile must not change Steam Cloud
            var isGameFolder = string.Equals(Path.TrimEndingDirectorySeparator(folder), Environment.ExpandEnvironmentVariables(DefaultFolder), StringComparison.OrdinalIgnoreCase);
            stores = HonourRuns.FindStores(folder, isGameFolder ? Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string : null);
            var (runs, unreadable) = await Task.Run(() => HonourRuns.Load(stores));
            runList.ItemsSource = runs;
            runList.SelectedIndex = runs.Count > 0 ? 0 : -1;
            status.Text = unreadable > 0 ? $"Unreadable files: {unreadable}" : runs.Count == 0 ? "No Honour runs found." : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status.Text = ex.Message;
        }
        finally { root.IsEnabled = true; }
    }

    void RunList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var run = runList.SelectedItem as HonourRun;
        restore.IsEnabled = run?.IsLost == true;
        savePicture.Source = run == null ? null : LoadPicture(run.Save);
    }

    static BitmapSource? LoadPicture(string save)
    {
        try
        {
            if (HonourRuns.ReadThumbnail(save) is not { } webp) { return null; }
            using var image = new MagickImage(webp);
            return BitmapFrame.Create(new MemoryStream(image.ToByteArray(MagickFormat.Bmp)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch (Exception ex) when (ex is IOException or MagickException) { return null; }
    }

    async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (runList.SelectedItem is not HonourRun run) { return; }
        root.IsEnabled = false;
        status.Text = "Restoring...";
        try
        {
            await Task.Run(() => HonourRuns.Restore(run.Id, stores, Backups));
            await LoadRuns();
            status.Text = "Honour Mode restored. " + status.Text;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            await LoadRuns();
        }
    }

    void OpenBackups_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Backups);
        Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{Backups}\"");
    }
}
