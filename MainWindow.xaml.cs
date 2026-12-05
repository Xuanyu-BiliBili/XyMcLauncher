using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.IO;
using Windows.Storage;
using Windows.Storage.Pickers;
using System.Threading;
using System.Diagnostics;

namespace XyMcLauncher
{
    public sealed partial class MainWindow : Window
    {
        private readonly ApplicationDataContainer _settings = ApplicationData.Current.LocalSettings;
        private static readonly HttpClient Http = new(new DownloadSourceHandler()) { Timeout = TimeSpan.FromSeconds(20) };
        private bool _loadingVersions;
        private int? _loadedSource;
        private readonly List<VersionInfo> _versions = new();
        private VersionInfo? _selectedVersion;
        private CancellationTokenSource? _installCancellation;
        private CancellationTokenSource? _loginCancellation;
        private MinecraftSession? _account;
        private Process? _gameProcess;
        private string? _selectedLoaderType;
        private LoaderInstaller? _selectedLoader;
        private int _loaderRequest;
        private bool _loaderInstalling;
        private CancellationTokenSource? _loaderCancellation;
        private bool _refreshingHome;

        public MainWindow()
        {
            StartupLog.Write("MainWindow constructor");
            InitializeComponent();
            StartupLog.Write("MainWindow XAML initialized");
            LoadSettings();
            if (MicrosoftLogin.HasSavedAccount()) AccountStatus.Text = "已保存账户，启动时将刷新登录。";
            StartupLog.Write("Settings loaded");
            Navigation.SelectedItem = Navigation.MenuItems[0];
            StartupLog.Write("Home selected");
            _ = ScanJavaAsync();
        }

        private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is not NavigationViewItem item) return;
            string? page = item.Tag as string;
            HomePage.Visibility = page == "home" ? Visibility.Visible : Visibility.Collapsed;
            DownloadPage.Visibility = page == "download" ? Visibility.Visible : Visibility.Collapsed;
            VersionDetailPage.Visibility = Visibility.Collapsed;
            SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
            LogsPage.Visibility = page == "logs" ? Visibility.Visible : Visibility.Collapsed;
            AccountPage.Visibility = page == "account" ? Visibility.Visible : Visibility.Collapsed;
            ModsPage.Visibility = page == "mods" ? Visibility.Visible : Visibility.Collapsed;
            if (page == "download" && (_installCancellation != null || _loaderInstalling))
            {
                DownloadPage.Visibility = Visibility.Collapsed;
                VersionDetailPage.Visibility = Visibility.Visible;
            }
            int source = _settings.Values["DownloadSource"] is int saved ? saved : 0;
            if (page == "download" && _loadedSource != source) _ = LoadVersionsAsync();
            if (page == "home") RefreshHome();
        }

        private void GoToAccount_Click(object sender, RoutedEventArgs e) => Navigation.SelectedItem = Navigation.MenuItems[4];
        private void GoToDownload_Click(object sender, RoutedEventArgs e) => Navigation.SelectedItem = Navigation.MenuItems[1];

        private void HomeVersion_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_refreshingHome && HomeVersion.SelectedItem is string id)
            {
                _settings.Values["SelectedVersion"] = id;
                HomeVersionStatus.Text = "已安装 · " + id;
            }
        }

        private void RefreshHome()
        {
            if (HomeVersion == null) return;
            HomeAccount.Text = _account != null ? "微软账户 · " + _account.Name :
                MicrosoftLogin.HasSavedAccount() ? "微软账户 · 已保存，启动时验证" :
                _settings.Values["LastAccountDisplay"] as string ?? "未登录";
            HomeActivity.Text = _settings.Values["LastActivity"] as string ?? "暂无活动";
            _refreshingHome = true;
            try
            {
                string root = GameRoot;
                string versionsDir = Path.Combine(root, "versions");
                string[] versions = Directory.Exists(versionsDir)
                    ? Directory.GetDirectories(versionsDir).Select(Path.GetFileName)
                        .Where(id => id != null && IsLaunchableVersion(root, id))
                        .Cast<string>().OrderByDescending(id => id, StringComparer.OrdinalIgnoreCase).ToArray()
                    : Array.Empty<string>();
                HomeVersion.ItemsSource = versions;
                string? saved = _settings.Values["SelectedVersion"] as string;
                HomeVersion.SelectedIndex = Array.IndexOf(versions, saved);
                if (HomeVersion.SelectedIndex < 0 && versions.Length > 0) HomeVersion.SelectedIndex = 0;
                if (HomeVersion.SelectedItem is string selected)
                {
                    _settings.Values["SelectedVersion"] = selected;
                    HomeVersionStatus.Text = "已安装 · " + selected;
                }
                else HomeVersionStatus.Text = "尚未安装游戏，请前往下载。";

                string saves = Path.Combine(root, "saves");
                var latest = Directory.Exists(saves) ? Directory.EnumerateDirectories(saves)
                    .Select(dir => new { Name = Path.GetFileName(dir), File = Path.Combine(dir, "level.dat") })
                    .Where(world => File.Exists(world.File))
                    .OrderByDescending(world => File.GetLastWriteTimeUtc(world.File)).FirstOrDefault() : null;
                HomeWorld.Text = latest == null ? "暂无记录" : latest.Name + "（根据存档更新时间）";
                string options = Path.Combine(root, "options.txt");
                string? server = File.Exists(options) ? File.ReadLines(options)
                    .FirstOrDefault(line => line.StartsWith("lastServer:", StringComparison.Ordinal)) : null;
                string address = server == null ? "" : server["lastServer:".Length..].Trim();
                HomeServer.Text = string.IsNullOrWhiteSpace(address) ? "暂无记录" : address + "（游戏保存的最近服务器）";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                HomeVersionStatus.Text = "无法读取游戏目录：" + ex.Message;
                HomeWorld.Text = "无法读取";
                HomeServer.Text = "无法读取";
            }
            finally { _refreshingHome = false; }
        }

        private static bool IsLaunchableVersion(string root, string id)
        {
            try
            {
                var (_, client) = VersionInheritance.Resolve(root, id);
                return File.Exists(Path.Combine(root, "versions", client, client + ".jar"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException) { return false; }
        }

        private void LoadSettings()
        {
            GameDirectoryBox.Text = _settings.Values["GameDirectory"] as string ?? string.Empty;
            JavaPathBox.Text = _settings.Values["JavaPath"] as string ?? string.Empty;
            if (_settings.Values["MemoryMb"] is int memory) MemoryBox.Value = memory;
            if (_settings.Values["Theme"] is int theme && theme >= 0 && theme <= 2) ThemeBox.SelectedIndex = theme;
            if (_settings.Values["DownloadSource"] is int source && source >= 0 && source <= 2) SourceBox.SelectedIndex = source;
            else SourceBox.SelectedIndex = 2;
            DownloadSourceHandler.Mode = SourceBox.SelectedIndex;
            if (_settings.Values["ParallelDownloads"] is int parallel && parallel >= 1 && parallel <= 16) ParallelDownloadsBox.Value = parallel;
            ApplyTheme();
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (double.IsNaN(MemoryBox.Value) || MemoryBox.Value < 512 || MemoryBox.Value > 65536)
            {
                SaveStatus.Text = "请输入 512 到 65536 MB 之间的内存。";
                return;
            }
            if (double.IsNaN(ParallelDownloadsBox.Value) || ParallelDownloadsBox.Value < 1 || ParallelDownloadsBox.Value > 16)
            {
                SaveStatus.Text = "同时下载数应在 1 到 16 之间。";
                return;
            }
            try
            {
                if (!string.IsNullOrWhiteSpace(GameDirectoryBox.Text))
                    _ = Path.GetFullPath(GameDirectoryBox.Text.Trim());
                if (!string.IsNullOrWhiteSpace(JavaPathBox.Text) &&
                    (!File.Exists(JavaPathBox.Text.Trim()) ||
                     !new[] { "java.exe", "javaw.exe" }.Contains(Path.GetFileName(JavaPathBox.Text.Trim()), StringComparer.OrdinalIgnoreCase)))
                {
                    SaveStatus.Text = "请选择存在的 java.exe 或 javaw.exe。";
                    return;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                SaveStatus.Text = "下载位置无效：" + ex.Message;
                return;
            }
            _settings.Values["GameDirectory"] = GameDirectoryBox.Text.Trim();
            _settings.Values["JavaPath"] = JavaPathBox.Text.Trim();
            _settings.Values["MemoryMb"] = (int)MemoryBox.Value;
            _settings.Values["Theme"] = ThemeBox.SelectedIndex;
            _settings.Values["DownloadSource"] = SourceBox.SelectedIndex;
            DownloadSourceHandler.Mode = SourceBox.SelectedIndex;
            _settings.Values["ParallelDownloads"] = (int)ParallelDownloadsBox.Value;
            ApplyTheme();
            SaveStatus.Text = "设置已保存";
        }

        private async void BrowseGameDirectory_Click(object sender, RoutedEventArgs e)
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) GameDirectoryBox.Text = folder.Path;
        }

        private async void BrowseJava_Click(object sender, RoutedEventArgs e)
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".exe");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file != null) JavaPathBox.Text = file.Path;
        }

        private async void ScanJava_Click(object sender, RoutedEventArgs e) => await ScanJavaAsync();

        private async Task ScanJavaAsync()
        {
            JavaStatus.Text = "正在扫描 Java…";
            string selectedPath = JavaPathBox.Text;
            var paths = await Task.Run(JavaDiscovery.Find);
            var results = await Task.WhenAll(paths.Select(JavaDiscovery.InspectAsync));
            DetectedJavaBox.Items.Clear();
            DetectedJavaBox.Items.Add("自动选择");
            foreach (var result in results) DetectedJavaBox.Items.Add(result);
            DetectedJavaBox.SelectedIndex = 0;
            if (!string.IsNullOrWhiteSpace(selectedPath))
            {
                int selectedIndex = Array.FindIndex(paths.ToArray(), path => path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
                if (selectedIndex >= 0) DetectedJavaBox.SelectedIndex = selectedIndex + 1;
                JavaPathBox.Text = selectedPath;
            }
            JavaStatus.Text = paths.Count == 0
                ? "未发现 Java；可手动选择 java.exe 或 javaw.exe。"
                : $"发现 {paths.Count} 个 Java 程序。启动时会查找与游戏要求匹配的 Java 版本。";
        }

        private void DetectedJava_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DetectedJavaBox.SelectedIndex > 0 && DetectedJavaBox.SelectedItem is JavaDiscovery.JavaInfo java)
                JavaPathBox.Text = java.Path;
            else if (DetectedJavaBox.SelectedIndex == 0)
                JavaPathBox.Text = "";
        }

        private async void RefreshVersions_Click(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

        private void VersionsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_installCancellation != null || _loaderInstalling || e.ClickedItem is not VersionInfo version) return;
            _selectedVersion = version;
            ResetLoaderLists();
            VersionDetailTitle.Text = version.Id;
            VersionDetailInfo.Text = $"{version.Display}　·　发布时间：{version.ReleaseTime}";
            InstallLocation.Text = "安装位置：" + GameRoot;
            InstallProgressBar.Visibility = Visibility.Collapsed;
            InstallStatus.Text = "";
            DownloadPage.Visibility = Visibility.Collapsed;
            VersionDetailPage.Visibility = Visibility.Visible;
        }

        private string GameRoot => string.IsNullOrWhiteSpace(GameDirectoryBox.Text)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft")
            : Path.GetFullPath(GameDirectoryBox.Text.Trim());

        private async void InstallVersion_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedVersion is null || _installCancellation != null || _loaderInstalling) return;
            _installCancellation = new CancellationTokenSource();
            CancelInstallButton.IsEnabled = true;
            InstallButton.IsEnabled = false;
            InstallProgressBar.Visibility = Visibility.Visible;
            InstallProgressBar.IsIndeterminate = true;
            InstallStatus.Text = "正在准备安装…";
            try
            {
                bool mirror = (_settings.Values["DownloadSource"] is int source ? source : 0) == 1;
                int parallel = _settings.Values["ParallelDownloads"] is int value ? value : 4;
                var installer = new MinecraftInstaller(GameRoot, mirror, parallel);
                var progress = new Progress<InstallProgress>(item =>
                {
                    InstallProgressBar.IsIndeterminate = item.Total == 0;
                    if (item.Total > 0) InstallProgressBar.Value = 100.0 * item.Completed / item.Total;
                    InstallStatus.Text = item.Total == 0 ? item.Current : $"{item.Completed}/{item.Total} · 剩余 {item.Total - item.Completed} 个文件 · 已传输 {item.Bytes / 1048576.0:F1} MB · 平均 {item.BytesPerSecond / 1048576.0:F2} MB/s";
                });
                await installer.InstallAsync(_selectedVersion, progress, _installCancellation.Token);
                InstallProgressBar.IsIndeterminate = false;
                InstallProgressBar.Value = 100;
                InstallStatus.Text = "安装完成，文件已通过 SHA-1 校验。";
                _settings.Values["LastActivity"] = $"已安装 {_selectedVersion.Id} · {DateTime.Now:g}";
                _settings.Values["SelectedVersion"] = _selectedVersion.Id;
            }
            catch (OperationCanceledException)
            {
                InstallProgressBar.IsIndeterminate = false;
                InstallStatus.Text = "下载已取消。再次安装时会跳过已校验的文件。";
            }
            catch (Exception ex)
            {
                InstallProgressBar.IsIndeterminate = false;
                InstallStatus.Text = $"安装失败：{ex.Message}。点击按钮可重试，已校验的文件会跳过。";
            }
            finally
            {
                _installCancellation.Dispose();
                _installCancellation = null;
                InstallButton.IsEnabled = true;
                CancelInstallButton.IsEnabled = false;
                InstallButton.Content = "安装 / 修复 / 重试";
            }
        }

        private void CancelInstall_Click(object sender, RoutedEventArgs e)
        {
            CancelInstallButton.IsEnabled = false;
            _installCancellation?.Cancel();
            _loaderCancellation?.Cancel();
        }

        private string SelectedModLoader => ((ComboBoxItem)ModLoader.SelectedItem).Content.ToString()!.ToLowerInvariant();

        private void ResetLoaderLists()
        {
            _loaderRequest++;
            _selectedLoaderType = null;
            _selectedLoader = null;
            ForgeExpander.IsExpanded = false;
            NeoForgeExpander.IsExpanded = false;
            FabricExpander.IsExpanded = false;
            ForgeVersions.ItemsSource = null;
            NeoForgeVersions.ItemsSource = null;
            FabricVersions.ItemsSource = null;
            ForgeStatus.Text = NeoForgeStatus.Text = FabricStatus.Text = "展开以加载版本";
            LoaderDownloadButton.IsEnabled = false;
            LoaderStatus.Text = "未选择加载器，安装原版";
        }

        private async void Loader_Expanding(Expander sender, ExpanderExpandingEventArgs args)
        {
            if (_selectedVersion == null) return;
            string type = (string)sender.Tag;
            var list = type == "Forge" ? ForgeVersions : type == "NeoForge" ? NeoForgeVersions : FabricVersions;
            var status = type == "Forge" ? ForgeStatus : type == "NeoForge" ? NeoForgeStatus : FabricStatus;
            string game = _selectedVersion.Id;
            int request = _loaderRequest;
            if (list.ItemsSource != null) return;
            status.Text = "正在查询…";
            try
            {
                bool mirror = _settings.Values["DownloadSource"] is int source && source == 1;
                var versions = await LoaderDownloads.GetAsync(type, game, mirror);
                if (request != _loaderRequest) return;
                list.ItemsSource = versions;
                status.Text = versions.Count == 0 ? "没有可用版本" : $"可用版本（{versions.Count}）";
            }
            catch (Exception ex) { if (request == _loaderRequest) status.Text = "查询失败：" + ex.Message + "；收起后重新展开可重试。"; }
        }

        private void LoaderVersion_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not LoaderInstaller version) return;
            var list = (ListView)sender;
            ForgeVersions.SelectedItem = NeoForgeVersions.SelectedItem = FabricVersions.SelectedItem = null;
            list.SelectedItem = version;
            _selectedLoaderType = ReferenceEquals(list, ForgeVersions) ? "Forge" : ReferenceEquals(list, NeoForgeVersions) ? "NeoForge" : "Fabric";
            _selectedLoader = version;
            LoaderStatus.Text = $"已选择 {_selectedLoaderType} {version.Version}";
            LoaderDownloadButton.IsEnabled = true;
        }

        private async void LoaderDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_loaderInstalling || _installCancellation != null || _selectedLoader is not LoaderInstaller installer || _selectedLoaderType == null || _selectedVersion == null) return;
            _loaderInstalling = true;
            _loaderCancellation = new CancellationTokenSource();
            LoaderDownloadButton.IsEnabled = false;
            InstallButton.IsEnabled = false;
            CancelInstallButton.IsEnabled = true;
            ForgeExpander.IsEnabled = NeoForgeExpander.IsEnabled = FabricExpander.IsEnabled = false;
            try
            {
                bool mirror = _settings.Values["DownloadSource"] is int source && source == 1;
                string type = _selectedLoaderType;
                string game = _selectedVersion.Id;
                if (type == "Fabric")
                {
                    if (_versions.Count == 0 || _loadedSource != (mirror ? 1 : 0)) await LoadVersionsAsync();
                    var vanilla = _versions.FirstOrDefault(v => v.Id == game);
                    if (vanilla == null) throw new InvalidOperationException("找不到对应的原版游戏，请检查版本和网络。");
                    string root = GameRoot;
                    int parallel = _settings.Values["ParallelDownloads"] is int count ? count : 4;
                    var progress = new Progress<InstallProgress>(p => LoaderStatus.Text = p.Total > 0 ? $"准备原版：{p.Completed}/{p.Total}" : p.Current);
                    await new MinecraftInstaller(root, mirror, parallel).InstallAsync(vanilla, progress, _loaderCancellation.Token);
                    var fabricProgress = new Progress<string>(message => LoaderStatus.Text = message);
                    string id = await FabricInstaller.InstallAsync(root, game, installer.Version, mirror, fabricProgress);
                    _settings.Values["SelectedVersion"] = id;
                    _settings.Values["LastActivity"] = $"已安装 {id} · {DateTime.Now:g}";
                    if (InstallFabricApi.IsChecked == true)
                    {
                        LoaderStatus.Text = "正在获取 Fabric API…";
                        var apiVersions = await ModrinthClient.VersionsAsync("fabric-api", game, "fabric");
                        var api = apiVersions.FirstOrDefault() ?? throw new InvalidOperationException("Fabric 已安装，但没有找到匹配的 Fabric API。");
                        string mods = Path.Combine(root, "mods");
                        Directory.CreateDirectory(mods);
                        await ModrinthClient.DownloadAsync(api, mods);
                        LoaderStatus.Text = $"已安装 {id} 和 Fabric API。";
                    }
                    else LoaderStatus.Text = $"已安装 {id}。";
                }
                else
                {
                    if (_versions.Count == 0 || _loadedSource != (mirror ? 1 : 0)) await LoadVersionsAsync();
                    var vanilla = _versions.FirstOrDefault(v => v.Id == game);
                    if (vanilla == null) throw new InvalidOperationException("找不到对应原版，请检查版本和网络。");
                    string root = GameRoot;
                    int parallel = _settings.Values["ParallelDownloads"] is int count ? count : 4;
                    var progress = new Progress<InstallProgress>(p => LoaderStatus.Text = p.Total > 0 ? $"准备原版：{p.Completed}/{p.Total}" : p.Current);
                    await new MinecraftInstaller(root, mirror, parallel).InstallAsync(vanilla, progress, _loaderCancellation.Token);
                    LoaderStatus.Text = "正在下载并校验安装器…";
                    string directory = Path.Combine(root, "XyMcLauncher", "installers");
                    string path = await LoaderDownloads.DownloadAsync(installer, directory, mirror);
                    string java = _settings.Values["JavaPath"] as string ?? "";
                    string id = await ForgeInstaller.InstallAsync(root, game, path, java, new Progress<string>(s => LoaderStatus.Text = s), _loaderCancellation.Token);
                    _settings.Values["SelectedVersion"] = id;
                    _settings.Values["LastActivity"] = $"已安装 {id} · {DateTime.Now:g}";
                    LoaderStatus.Text = $"已安装 {id}，可在首页选择并启动。";
                }
            }
            catch (OperationCanceledException) { LoaderStatus.Text = "已取消安装；已下载文件保留以便重试。"; }
            catch (Exception ex) { LoaderStatus.Text = "安装失败：" + ex.Message; }
            finally
            {
                _loaderInstalling = false;
                _loaderCancellation.Dispose();
                _loaderCancellation = null;
                CancelInstallButton.IsEnabled = false;
                LoaderDownloadButton.IsEnabled = true;
                InstallButton.IsEnabled = true;
                ForgeExpander.IsEnabled = NeoForgeExpander.IsEnabled = FabricExpander.IsEnabled = true;
            }
        }

        private async void SearchMods_Click(object sender, RoutedEventArgs e)
        {
            ModSearchButton.IsEnabled = false;
            ModResults.ItemsSource = null;
            ModStatus.Text = "正在搜索 Modrinth…";
            try
            {
                var projects = await ModrinthClient.SearchAsync(ModQuery.Text.Trim(), ModGameVersion.Text.Trim(), SelectedModLoader);
                ModResults.ItemsSource = projects;
                ModStatus.Text = projects.Count == 0 ? "没有找到符合条件的模组。" : $"找到 {projects.Count} 条结果，点击查看版本。";
            }
            catch (Exception ex) { ModStatus.Text = "搜索失败：" + ex.Message; }
            finally { ModSearchButton.IsEnabled = true; }
        }

        private async void ModResults_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not ModProject project) return;
            string game = ModGameVersion.Text.Trim();
            string loader = SelectedModLoader;
            if (string.IsNullOrWhiteSpace(game))
            {
                ModStatus.Text = "请先填写 Minecraft 版本，再选择模组。";
                return;
            }
            ModStatus.Text = "正在获取兼容版本…";
            try
            {
                var versions = await ModrinthClient.VersionsAsync(project.Id, game, loader);
                if (versions.Count == 0) { ModStatus.Text = "未找到与所选游戏版本和加载器兼容的文件。"; return; }
                var versionBox = new ComboBox { ItemsSource = versions, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
                void UpdateDetails()
                {
                    if (versionBox.SelectedItem is not ModVersion selected) return;
                    details.Text = selected.RequiredDependencies.Length == 0 ? "未列出必需依赖。" :
                        "必需依赖（需手动安装）：\n" + string.Join("\n", selected.RequiredDependencies);
                }
                versionBox.SelectionChanged += (_, _) => UpdateDetails();
                UpdateDetails();
                var content = new StackPanel { Spacing = 12 };
                content.Children.Add(new TextBlock { Text = $"Minecraft {game} · {loader}\n选择兼容版本后，将选择 mods 文件夹保存。", TextWrapping = TextWrapping.Wrap });
                content.Children.Add(versionBox);
                content.Children.Add(details);
                content.Children.Add(new TextBlock { Text = "目前启动器尚不支持模组加载器；请使用已有加载器的游戏实例。", TextWrapping = TextWrapping.Wrap });
                var dialog = new ContentDialog { XamlRoot = RootGrid.XamlRoot, Title = project.Title, Content = content, PrimaryButtonText = "选择文件夹并下载", CloseButtonText = "取消" };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || versionBox.SelectedItem is not ModVersion choice) return;
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) { ModStatus.Text = "已取消下载。"; return; }
                ModStatus.Text = "正在下载并校验模组…";
                string path = await ModrinthClient.DownloadAsync(choice, folder.Path);
                ModStatus.Text = $"下载完成：{path}。请确认加载器与必需依赖已安装。";
            }
            catch (Exception ex) { ModStatus.Text = "获取或下载失败：" + ex.Message; }
        }

        private async void Login_Click(object sender, RoutedEventArgs e)
        {
            if (_loginCancellation != null) return;
            _loginCancellation = new CancellationTokenSource();
            LoginButton.IsEnabled = false;
            CancelLoginButton.IsEnabled = true;
            try
            {
                AccountStatus.Text = "正在获取登录验证码…";
                var code = await MicrosoftLogin.RequestDeviceCodeAsync(_loginCancellation.Token);
                AccountCode.Text = $"打开 {code.VerificationUri} 并输入验证码：{code.Code}";
                AccountStatus.Text = "请在浏览器中完成微软账户登录。";
                try { Process.Start(new ProcessStartInfo(code.VerificationUri) { UseShellExecute = true }); }
                catch (Exception) { AccountStatus.Text = "请手动打开下方网址完成登录。"; }
                _account = await MicrosoftLogin.CompleteDeviceLoginAsync(code, _loginCancellation.Token);
                AccountStatus.Text = "已登录：" + _account.Name;
                AccountCode.Text = "";
            }
            catch (OperationCanceledException) { AccountStatus.Text = "登录已取消或验证码已过期。"; AccountCode.Text = ""; }
            catch (Exception ex) { AccountStatus.Text = "登录失败：" + ex.Message; AccountCode.Text = ""; }
            finally { _loginCancellation.Dispose(); _loginCancellation = null; LoginButton.IsEnabled = true; CancelLoginButton.IsEnabled = false; }
        }

        private void CancelLogin_Click(object sender, RoutedEventArgs e) => _loginCancellation?.Cancel();

        private void Logout_Click(object sender, RoutedEventArgs e)
        {
            _loginCancellation?.Cancel();
            MicrosoftLogin.Forget();
            _account = null;
            _settings.Values.Remove("LastAccountDisplay");
            AccountStatus.Text = "已退出登录。";
            AccountCode.Text = "";
        }

        private async void LaunchGame_Click(object sender, RoutedEventArgs e)
        {
            LaunchButton.IsEnabled = false;
            try
            {
                if (_installCancellation != null || _loaderInstalling) throw new InvalidOperationException("请等待安装完成后再启动。");
                string root = GameRoot;
                var versions = Directory.Exists(Path.Combine(root, "versions"))
                    ? Directory.GetDirectories(Path.Combine(root, "versions")).Select(Path.GetFileName)
                        .Where(id => id != null && IsLaunchableVersion(root, id)).ToArray()
                    : Array.Empty<string>();
                if (versions.Length == 0) throw new InvalidOperationException("尚未发现已安装版本，请先安装游戏。");
                int selectedVersionIndex = Array.IndexOf(versions, _settings.Values["SelectedVersion"] as string);
                var versionBox = new ComboBox { Header = "已安装版本", ItemsSource = versions, SelectedIndex = Math.Max(0, selectedVersionIndex), HorizontalAlignment = HorizontalAlignment.Stretch };
                var nameBox = new TextBox { Header = "离线玩家名", Text = _settings.Values["OfflineName"] as string ?? "Player" };
                var accountBox = new ComboBox { Header = "账户类型", HorizontalAlignment = HorizontalAlignment.Stretch };
                accountBox.Items.Add("微软正版账户");
                bool allowOffline = new Windows.Globalization.GeographicRegion().CodeTwoLetter.Equals("CN", StringComparison.OrdinalIgnoreCase);
                if (allowOffline) accountBox.Items.Add("离线账户");
                accountBox.SelectedIndex = MicrosoftLogin.HasSavedAccount() || !allowOffline ? 0 : 1;
                nameBox.Visibility = accountBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
                accountBox.SelectionChanged += (_, _) =>
                    nameBox.Visibility = accountBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(versionBox);
                panel.Children.Add(accountBox);
                panel.Children.Add(nameBox);
                var dialog = new ContentDialog { XamlRoot = RootGrid.XamlRoot, Title = "启动 Minecraft", Content = panel, PrimaryButtonText = "启动", CloseButtonText = "取消" };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (accountBox.SelectedIndex == 1) _settings.Values["OfflineName"] = nameBox.Text.Trim();
                GameLog.Text = "";
                GameStatus.Text = "正在准备游戏…";
                Navigation.SelectedItem = Navigation.MenuItems[3];
                string java = _settings.Values["JavaPath"] as string ?? "";
                int memory = _settings.Values["MemoryMb"] is int mb ? mb : 4096;
                string versionId = (string)versionBox.SelectedItem;
                _settings.Values["SelectedVersion"] = versionId;
                string username = nameBox.Text.Trim();
                MinecraftSession? session = null;
                if (accountBox.SelectedIndex == 0)
                {
                    GameStatus.Text = "正在验证微软账户…";
                    session = await MicrosoftLogin.RefreshAsync(CancellationToken.None);
                    _account = session;
                    AccountStatus.Text = "已登录：" + session.Name;
                    username = session.Name;
                }
                using var process = await Task.Run(() => GameLauncher.StartAsync(root, versionId, java, memory, username, session));
                _gameProcess = process;
                StopGameButton.IsEnabled = true;
                _settings.Values["LastAccountDisplay"] = session == null ? "离线账户 · " + username : "微软账户 · " + session.Name;
                _settings.Values["LastActivity"] = $"已启动 {versionId} · {DateTime.Now:g}";
                GameStatus.Text = $"游戏运行中 · PID {process.Id}";
                var stdout = ReadGameLogAsync(process.StandardOutput, session?.AccessToken);
                var stderr = ReadGameLogAsync(process.StandardError, session?.AccessToken);
                await process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
                GameStatus.Text = $"游戏已退出 · 退出码 {process.ExitCode}" + (process.ExitCode == 0 ? "" : "，请查看下方日志。");
                _settings.Values["LastActivity"] = $"游戏 {versionId} 已退出 · 退出码 {process.ExitCode} · {DateTime.Now:g}";
            }
            catch (Exception ex)
            {
                GameStatus.Text = "启动失败：" + ex.Message;
                _settings.Values["LastActivity"] = "启动失败：" + ex.Message;
                Navigation.SelectedItem = Navigation.MenuItems[3];
            }
            finally { _gameProcess = null; StopGameButton.IsEnabled = false; LaunchButton.IsEnabled = true; }
        }

        private void StopGame_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_gameProcess == null || _gameProcess.HasExited) return;
                _gameProcess.Kill(entireProcessTree: true);
                StopGameButton.IsEnabled = false;
                GameStatus.Text = "正在结束游戏…";
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                GameStatus.Text = "结束游戏失败：" + ex.Message;
            }
        }

        private async Task ReadGameLogAsync(StreamReader reader, string? secret)
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (!string.IsNullOrEmpty(secret)) line = line.Replace(secret, "[已隐藏]", StringComparison.Ordinal);
                string text = GameLog.Text + line + Environment.NewLine;
                GameLog.Text = text.Length > 64000 ? text[^64000..] : text;
            }
        }

        private void BackToVersions_Click(object sender, RoutedEventArgs e)
        {
            if (_loaderInstalling || _installCancellation != null) return;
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
            VersionsList.ItemsSource = null;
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
                    _versions.Add(new VersionInfo(id, type ?? "", version.GetProperty("url").GetString() ?? "",
                        version.GetProperty("sha1").GetString() ?? "",
                        version.TryGetProperty("releaseTime", out var releaseTime) ? releaseTime.GetString() ?? "" : ""));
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
            var items = new List<object>(_versions.Count + 3);
            AddVersionGroup(items, "正式版", "release", ReleaseFilter?.IsChecked == true);
            AddVersionGroup(items, "快照", "snapshot", SnapshotFilter?.IsChecked == true);
            if (OtherFilter?.IsChecked == true)
            {
                bool headerAdded = false;
                foreach (var version in _versions)
                {
                    if (version.Type == "release" || version.Type == "snapshot") continue;
                    if (!headerAdded)
                    {
                        items.Add(new ListViewItem { Content = "旧版本及其他", IsEnabled = false });
                        headerAdded = true;
                    }
                    items.Add(version);
                }
            }
            VersionsList.ItemsSource = items;
        }

        private void AddVersionGroup(List<object> items, string title, string type, bool visible)
        {
            if (!visible) return;
            bool headerAdded = false;
            foreach (var version in _versions)
            {
                if (version.Type != type) continue;
                if (!headerAdded)
                {
                    items.Add(new ListViewItem { Content = title, IsEnabled = false });
                    headerAdded = true;
                }
                items.Add(version);
            }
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
