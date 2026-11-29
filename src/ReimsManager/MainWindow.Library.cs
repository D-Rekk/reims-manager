using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ReimsManager;

public partial class MainWindow
{
    private readonly List<VmEntry> machines = [];
    private bool consoleDetached;
    private string VmDirectory => selectedEntry?.Directory ?? Path.Combine(ManagerSettings.DataDirectory, "Setup");

    private void LoadLibrary()
    {
        machines.Clear();
        foreach (string path in settings.VirtualMachines.Distinct(StringComparer.OrdinalIgnoreCase)) {
            var entry = VmLibrary.Registered(path);
            machines.Add(entry);
            if (!entry.IsAvailable) AppendLog(UiText.Format($"VM を読み込めません: {path}\n{entry.Problem}\n"));
        }
        UpdateLibraryView();
        if (machines.Count > 0) Library.SelectedItem = machines.FirstOrDefault(x => string.Equals(x.File, settings.SelectedVm, StringComparison.OrdinalIgnoreCase)) ?? machines[0];
        else if (selectedEntry is not null) { selectedEntry = null; ResetVmContext(); }
        // Disconnected drives and malformed descriptors must not disappear on the next save.
        UpdatePowerControls();
    }

    private bool AddVm(VmEntry entry)
    {
        int existing = machines.FindIndex(x => string.Equals(x.File, entry.File, StringComparison.OrdinalIgnoreCase));
        if (existing < 0) machines.Add(entry); else machines[existing] = entry;
        settings.VirtualMachines = settings.VirtualMachines.Append(entry.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        bool saved = SavePreferences();
        LibrarySearch.Clear();
        UpdateLibraryView();
        Library.SelectedItem = machines.FirstOrDefault(x => string.Equals(x.File, entry.File, StringComparison.OrdinalIgnoreCase));
        return saved;
    }

    private async void VmChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Tabs is null || restoringSelection || e.Source != Library || Library.SelectedItem is not VmEntry entry || entry == selectedEntry) return;
        if (IsUiBusy || !DiscardPendingChanges()) {
            restoringSelection = true;
            try { Library.SelectedItem = selectedEntry; }
            finally { restoringSelection = false; }
            return;
        }
        selectedEntry = entry;
        ResetVmContext();
        VmTitle.Text = entry.Name; VmLocation.Text = entry.Directory;
        settings.SelectedVm = entry.File;
        SavePreferences();
        if (!selfTest) {
            await RefreshState();
            if (entry.IsAvailable && entry == selectedEntry && !closing && HasEngine && currentState != "unprepared") await ReadIdentity();
        }
    }

    internal void OpenVmFile(string file)
    {
        if (IsUiBusy) return;
        try {
            var entry = VmLibrary.Open(file);
            if (!DiscardPendingChanges() || !RestoreSettingsDrafts()) return;
            AddVm(entry);
        } catch (Exception error) { ShowError(error.Message); }
    }

    private void OpenVm(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy) return;
        var dialog = new OpenFileDialog { Filter = UiText.T("Reims 仮想マシン|*.reimsvm"), Title = UiText.T("保存済みの VM を開く") };
        if (dialog.ShowDialog(this) == true) OpenVmFile(dialog.FileName);
    }

    private async void ReloadLibrary(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges() || !RestoreSettingsDrafts()) return;
        var saved = ManagerSettings.Load(out var warning);
        bool engineChanged = saved.EngineRoot != settings.EngineRoot || saved.QemuExecutable != settings.QemuExecutable;
        bool adoptEngine = !HasVm || currentState is "stopped" or "unprepared";
        settings.SynchronizeFrom(saved, adoptEngine);
        if (engineChanged) {
            if (adoptEngine) { Root.Text = settings.EngineRoot; ResetVmContext(); }
            else ShowError(UiText.T("別のウィンドウでエンジンの設定が変わりました。現在の接続を維持しています。VM の完全終了後にライブラリを更新すると反映します。"));
        }
        LoadLibrary();
        RestoreClipboardPreference();
        loadedHardware = false;
        if (warning is not null) ShowError(warning);
        await RefreshState();
    }

    private void OpenPreferencesFolder(object sender, RoutedEventArgs e)
    {
        try {
            Directory.CreateDirectory(ManagerSettings.DataDirectory);
            Process.Start(new ProcessStartInfo(ManagerSettings.DataDirectory) { UseShellExecute = true });
        } catch (Exception error) { ShowError(error.Message); }
    }

    private async void ImportPreferences(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        var dialog = new OpenFileDialog { Filter = UiText.T("Reims Manager の設定|*.json"), FileName = "settings.json", Title = UiText.T("以前のアプリ設定を取り込む") };
        if (dialog.ShowDialog(this) != true) return;
        try {
            if (!RestoreSettingsDrafts()) return;
            settings.Import(dialog.FileName);
            Root.Text = settings.EngineRoot;
            LoadLibrary();
            RestoreClipboardPreference();
            loadedHardware = false;
            if (settings.LastSaveWarning is { } warning) ShowError(warning);
            await RefreshState();
        } catch (Exception error) { ShowError(error.Message); }
    }

    private VmEntry? CreateVm()
    {
        if (!HasEngine) { ShowError(UiText.T("先に Reims エンジンを設定してください。VM ファイルはまだ作成していません。")); return null; }
        var dialog = new SaveFileDialog { Filter = UiText.T("Reims 仮想マシン|*.reimsvm"), DefaultExt = ".reimsvm", AddExtension = true,
            FileName = "macOS.reimsvm", Title = UiText.T("新しい VM の名前と保存先"), OverwritePrompt = true,
            InitialDirectory = Directory.Exists(VmLibrary.DefaultRoot) ? VmLibrary.DefaultRoot : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        if (dialog.ShowDialog(this) != true || !DiscardPendingChanges()) return null;
        string directory = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, Path.GetFileNameWithoutExtension(dialog.FileName) + ".data");
        try {
            var entry = VmLibrary.Create(dialog.FileName, directory);
            hardwareDirty = identityDirty = false;
            return AddVm(entry) ? entry : null;
        } catch (Exception error) { ShowError(error.Message); return null; }
    }

    private async void NewVm(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        NewVmRequest? request = null;
        string? ggEngineRoot = null;
        busy = true; UpdatePowerControls();
        try {
            if (!HasEngine && !SelectSetupEngine(continueToVm: true)) return;
            var wizard = new NewVmWindow((action, arguments, elevate, cancellation) =>
                Execute(action, arguments, elevate, cancellation: cancellation)) { Owner = this };
            if (wizard.ShowDialog() == true) request = wizard.Request;
            if (request is not null && (request.GoldenGateProfile || request.Installer.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase))) {
                ggEngineRoot = ResolveOrInstallGoldenGateEngineRoot();
                if (ggEngineRoot is null) return;
            }
        } catch (Exception error) { ShowError(error.Message); return; }
        finally { busy = false; UpdatePowerControls(); }
        if (request is null) return;
        try {
            var entry = VmLibrary.Create(request.Vm.File, request.Vm.Directory);
            hardwareDirty = identityDirty = false;
            if (!AddVm(entry)) return;
            Iso.Text = request.Installer.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase) ? "" : request.Installer;
            NewDiskSize.Text = request.DiskGiB.ToString();
            Cpus.Text = request.Cpus.ToString(); Memory.Text = request.MemoryMiB.ToString();
            await RefreshState();
            if (entry != selectedEntry) return;
            var setupArgs = new List<string> {
                "-Iso", request.Installer, "-DiskGiB", request.DiskGiB.ToString(),
                "-Cpus", request.Cpus.ToString(), "-MemoryMiB", request.MemoryMiB.ToString()
            };
            if (request.GoldenGateProfile) setupArgs.Add("-GoldenGateProfile");
            if (!string.IsNullOrWhiteSpace(ggEngineRoot)) {
                setupArgs.Add("-EngineRootOverride");
                setupArgs.Add(ggEngineRoot);
            }
            if (!await Operate("Setup", [.. setupArgs])) return;
            ConnectIso.IsChecked = !request.Installer.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase);
            if (request.AutoStart) await StartPreparedVm(entry, request.Cpus, request.MemoryMiB);
            else { StatusDetail.Text = UiText.T("VM の準備ができました。上の「起動」から macOS のインストール・起動を始められます。"); UpdatePowerControls(); }
        } catch (Exception error) { ShowError(error.Message); }
    }

    private string? ResolveOrInstallGoldenGateEngineRoot()
    {
        var candidateRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.EngineRoot))
            candidateRoots.Add(settings.EngineRoot);
        foreach (var vm in machines) {
            try {
                string cfg = Path.Combine(vm.Directory, "state", "config.json");
                if (File.Exists(cfg)) {
                    var node = ReimsManager.Services.AtomicFileStore.ReadJsonNode(cfg).AsObject();
                    if (node["engine_root"]?.GetValue<string>() is { Length: > 0 } root)
                        candidateRoots.Add(root);
                }
            } catch { }
        }
        if (ReimsManager.Services.NativeEngineService.TryFindInstalledGoldenGateEngine(candidateRoots) is { } existing)
            return existing;
        return SelectOrDownloadEngineFolder("golden-gate-engine-lock.json");
    }

    private async Task StartPreparedVm(VmEntry entry, int cpus, int memory)
    {
        long version = contextVersion;
        busy = true; UpdatePowerControls();
        SetupRequirements? requirements = null;
        try {
            requirements = SetupRequirements.Parse(await Execute("GetPrerequisites", ["-Cpus", cpus.ToString(), "-MemoryMiB", memory.ToString()], cancellation: statusCancellation.Token));
        } catch (Exception error) { ShowError(UiText.T("自動起動を保留しました。必要条件を確認してから起動してください。\n") + error.Message); }
        finally { busy = false; UpdatePowerControls(); }
        if (version != contextVersion || entry != selectedEntry || closing) return;
        if (requirements?.StartReady == true) await Operate("Start");
        else { StatusDetail.Text = UiText.T("VM の準備は完了しました。自動起動は保留しています。空き RAM と Windows の再起動要否を確認してください。"); UpdatePowerControls(); }
    }

    private async void ImportVm(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        if (!HasEngine) {
            busy=true; UpdatePowerControls();
            try { if (!SelectSetupEngine()) return; }
            catch (Exception error) { ShowError(error.Message); return; }
            finally { busy=false; UpdatePowerControls(); }
        }
        var disk = new OpenFileDialog { Filter = UiText.T("仮想ディスク|*.vmdk;*.qcow2;*.img;*.raw"), Title = UiText.T("完全に停止した VM のディスクを選択（元データは保持）") };
        if (disk.ShowDialog(this) != true) return;
        var ggChoice = MessageBox.Show(
            this,
            UiText.T("取り込む仮想ディスクを macOS 27 Golden Gate (Experimental / Route A) 構成にしますか？") + "\n\n" +
            UiText.T("「はい」: Golden Gate (reims-graphics-pci / 緩和プロファイル)") + "\n" +
            UiText.T("「いいえ」: 標準構成 (Tahoe / apple-gfx-pci)"),
            UiText.T("仮想ディスクの取り込み構成"),
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        if (ggChoice == MessageBoxResult.Cancel) return;
        string? ggEngineRoot = null;
        if (ggChoice == MessageBoxResult.Yes) {
            busy = true; UpdatePowerControls();
            try { ggEngineRoot = ResolveOrInstallGoldenGateEngineRoot(); }
            catch (Exception error) { ShowError(error.Message); return; }
            finally { busy = false; UpdatePowerControls(); }
            if (ggEngineRoot is null) return;
        }
        if (CreateVm() is not { } entry) return;
        await RefreshState();
        if (entry != selectedEntry) return;
        var importArgs = new List<string> { "-DiskPath", disk.FileName };
        if (ggChoice == MessageBoxResult.Yes) {
            importArgs.Add("-GoldenGateProfile");
            if (!string.IsNullOrWhiteSpace(ggEngineRoot)) {
                importArgs.Add("-EngineRootOverride");
                importArgs.Add(ggEngineRoot);
            }
        }
        if (await Operate("ImportDisk", [.. importArgs])) { await ReadIdentity(); Tabs.SelectedIndex = 0; }
    }

    private void RevealVm(object sender, RoutedEventArgs e)
    {
        if (selectedEntry is null) return;
        string? folder = Directory.Exists(VmDirectory) ? VmDirectory : Path.GetDirectoryName(selectedEntry!.File);
        try {
            if (Directory.Exists(folder)) Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            else ShowError(UiText.T("VM の保存先が見つかりません。ドライブの接続を確認してください。"));
        } catch (Exception error) { ShowError(error.Message); }
    }

    private async void RemoveVmFromLibrary(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || selectedEntry is not { } entry) return;
        if (currentState is not ("stopped" or "unprepared" or "unknown")) {
            ShowError(UiText.T("実行中または一時停止中の VM は一覧から削除できません。先に完全終了してください。"));
            return;
        }
        if (!DiscardPendingChanges()) return;
        if (!Confirm(UiText.Format($"「{entry.Name}」をライブラリの一覧から削除しますか？\n（VM フォルダーや仮想ディスクなどのファイルは削除しません）")))
            return;
        settings.VirtualMachines = settings.VirtualMachines
            .Where(path => !string.Equals(path, entry.File, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (string.Equals(settings.SelectedVm, entry.File, StringComparison.OrdinalIgnoreCase))
            settings.SelectedVm = "";
        SavePreferences();
        LoadLibrary();
        await RefreshState();
    }

    private void ShowPowerMenu(object sender, RoutedEventArgs e)
    {
        var menu = ((Button)sender).ContextMenu;
        menu.FontFamily = FontFamily; menu.FontSize = FontSize;
        menu.PlacementTarget = (Button)sender; menu.IsOpen = true;
    }
    private void PrepareStartConsole()
    {
        consoleDetached = false; presentation.ShowConsole(); Tabs.SelectedIndex = 1;
    }
    private async void MenuAction(object sender, RoutedEventArgs e) => await Operate(((MenuItem)sender).Tag.ToString()!);
    private void OpenSoundSettings(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
    private void PopOutConsole(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !RequireAction("Console") || !TryCloseSettings()) return;
        consoleDetached = true; ConsoleView.Detach(); ConsoleView.Visibility = Visibility.Hidden;
        ConsolePlaceholder.Visibility = Visibility.Visible; UpdatePowerControls();
    }
    private void DockConsole(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !RequireAction("Console") || !TryCloseSettings()) return;
        consoleDetached = false; presentation.ShowConsole(); Tabs.SelectedIndex = 1;
        UpdatePowerControls(); UpdateLayout(); UpdateConsole();
    }
    private void TabChanged(object sender, SelectionChangedEventArgs e) { if (e.Source == Tabs && ConsoleView is not null) { SyncNavigation(); UpdateConsole(); UpdatePowerControls(); } }

    private void UpdateConsole()
    {
        if (SettingsOpen || OverlayOpen || consoleDetached) { ConsoleView.Visibility = Visibility.Hidden; return; }
        if (selfTest && !useFixtureConsole || latest.ValueKind != JsonValueKind.Object) return;
        if (currentState is "shutdown" or "stopped" or "unprepared") {
            ConsoleView.Visibility = Visibility.Hidden; ConsolePlaceholder.Visibility = Visibility.Visible; return;
        }
        // Never attach a new child from stale metadata after an unknown status result.
        if (currentState == "unknown") {
            ConsoleView.Visibility = ConsoleView.Attached ? Visibility.Visible : Visibility.Hidden;
            ConsolePlaceholder.Visibility = ConsoleView.Attached ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        if (latest.TryGetProperty("runtime", out var runtime) && runtime.ValueKind == JsonValueKind.Object) {
            try {
                ConsoleView.Visibility = Visibility.Visible;
                if (ConsoleView.Attach(runtime.GetProperty("pid").GetInt32(), runtime.GetProperty("start_ticks").GetInt64(), runtime.GetProperty("executable").GetString()!)) {
                    ConsolePlaceholder.Visibility = Visibility.Collapsed; return;
                }
            } catch (Exception error) { AppendLog(error.Message + "\n"); }
        }
        ConsoleView.Visibility = Visibility.Hidden; ConsolePlaceholder.Visibility = Visibility.Visible;
    }
}
