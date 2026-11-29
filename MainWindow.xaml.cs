using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Storage;

namespace XyMcLauncher
{
    public sealed partial class MainWindow : Window
    {
        private readonly ApplicationDataContainer _settings = ApplicationData.Current.LocalSettings;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
        private bool _loadingVersions;
        private int? _loadedSource;
        private readonly List<(string Id, string Type)> _versions = new();

        public MainWindow()
        {
            InitializeComponent();
            LoadSettings();
            Navigation.SelectedItem = Navigation.MenuItems[0];
        }

        private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is not NavigationViewItem item) return;
            string? page = item.Tag as string;
            HomePage.Visibility = page == "home" ? Visibility.Visible : Visibility.Collapsed;
            DownloadPage.Visibility = page == "download" ? Visibility.Visible : Visibility.Collapsed;
            VersionDetailPage.Visibility = Visibility.Collapsed;
            SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
            int source = _settings.Values["DownloadSource"] is int saved ? saved : 0;
            if (page == "download" && _loadedSource != source) _ = LoadVersionsAsync();
        }

        private void LoadSettings()
        {
            GameDirectoryBox.Text = _settings.Values["GameDirectory"] as string ?? string.Empty;
            JavaPathBox.Text = _settings.Values["JavaPath"] as string ?? string.Empty;
            if (_settings.Values["MemoryMb"] is int memory) MemoryBox.Value = memory;
            if (_settings.Values["Theme"] is int theme && theme >= 0 && theme <= 2) ThemeBox.SelectedIndex = theme;
            if (_settings.Values["DownloadSource"] is int source && source >= 0 && source <= 1) SourceBox.SelectedIndex = source;
            ApplyTheme();
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (double.IsNaN(MemoryBox.Value) || MemoryBox.Value < 512 || MemoryBox.Value > 65536)
            {
                SaveStatus.Text = "请输入 512 到 65536 MB 之间的内存。";
                return;
            }
            _settings.Values["GameDirectory"] = GameDirectoryBox.Text.Trim();
            _settings.Values["JavaPath"] = JavaPathBox.Text.Trim();
            _settings.Values["MemoryMb"] = (int)MemoryBox.Value;
            _settings.Values["Theme"] = ThemeBox.SelectedIndex;
            _settings.Values["DownloadSource"] = SourceBox.SelectedIndex;
            ApplyTheme();
            SaveStatus.Text = "设置已保存";
        }

        private async void RefreshVersions_Click(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

        private void VersionsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            VersionDetailTitle.Text = e.ClickedItem as string ?? "版本下载";
            DownloadPage.Visibility = Visibility.Collapsed;
            VersionDetailPage.Visibility = Visibility.Visible;
        }

        private void BackToVersions_Click(object sender, RoutedEventArgs e)
        {
            VersionDetailPage.Visibility = Visibility.Collapsed;
            DownloadPage.Visibility = Visibility.Visible;
        }

        private async Task LoadVersionsAsync()
        {
            if (_loadingVersions) return;
            _loadingVersions = true;
            int source = _settings.Values["DownloadSource"] is int saved ? saved : 0;
            string sourceName = source == 1 ? "BMCLAPI" : "官方";
            string url = source == 1
                ? "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json"
                : "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
            RefreshButton.IsEnabled = false;
            VersionsList.Items.Clear();
            _versions.Clear();
            _loadedSource = null;
            VersionStatus.Text = $"正在从{sourceName}源获取版本列表…";
            try
            {
                using var response = await Http.GetAsync(url);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync();
                using var document = await JsonDocument.ParseAsync(stream);
                int count = 0;
                foreach (var version in document.RootElement.GetProperty("versions").EnumerateArray())
                {
                    string? id = version.GetProperty("id").GetString();
                    string? type = version.GetProperty("type").GetString();
                    if (string.IsNullOrEmpty(id)) continue;
                    _versions.Add((id, type ?? ""));
                    count++;
                }
                UpdateVersionList();
                _loadedSource = source;
                VersionStatus.Text = $"已从{sourceName}源获取 {count} 个版本。";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
            {
                VersionStatus.Text = $"获取版本列表失败：{ex.Message}。请检查网络或切换下载源后重试。";
            }
            finally
            {
                RefreshButton.IsEnabled = true;
                _loadingVersions = false;
                int currentSource = _settings.Values["DownloadSource"] is int current ? current : 0;
                if (DownloadPage.Visibility == Visibility.Visible && source != currentSource)
                    _ = LoadVersionsAsync();
            }
        }

        private void VersionFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (VersionsList != null) UpdateVersionList();
        }

        private void UpdateVersionList()
        {
            VersionsList.Items.Clear();
            AddVersionGroup("正式版", "release", ReleaseFilter?.IsChecked == true);
            AddVersionGroup("快照", "snapshot", SnapshotFilter?.IsChecked == true);
            if (OtherFilter?.IsChecked == true)
            {
                var others = _versions.Where(v => v.Type != "release" && v.Type != "snapshot").ToList();
                if (others.Count > 0)
                {
                    VersionsList.Items.Add(new ListViewItem { Content = "旧版本及其他", IsEnabled = false });
                    foreach (var version in others)
                    {
                        string label = version.Type switch { "old_beta" => "旧版 Beta", "old_alpha" => "旧版 Alpha", _ => "其他" };
                        VersionsList.Items.Add($"{version.Id}  ·  {label}");
                    }
                }
            }
        }

        private void AddVersionGroup(string title, string type, bool visible)
        {
            if (!visible) return;
            var versions = _versions.Where(v => v.Type == type).ToList();
            if (versions.Count == 0) return;
            VersionsList.Items.Add(new ListViewItem { Content = title, IsEnabled = false });
            foreach (var version in versions) VersionsList.Items.Add($"{version.Id}  ·  {title}");
        }

        private void ApplyTheme()
        {
            RootGrid.RequestedTheme = ThemeBox.SelectedIndex switch
            {
                1 => ElementTheme.Light,
                2 => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }
    }
}
