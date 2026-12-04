using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ReimsManager.Services;

namespace ReimsManager;

public partial class MainWindow
{
    internal sealed record ShareFolderListItem(string Name, string Path, bool ReadOnly, string ModeLabel);

    internal sealed class DriveShareItem(string letter, string label, bool isChecked)
    {
        public string Letter { get; } = letter;
        public string Label { get; } = label;
        public bool IsChecked { get; set; } = isChecked;
    }

    private GuestToolsServer? guestToolsServer;
    private bool syncingGuestToolsUi;
    private readonly ObservableCollection<ShareFolderListItem> sharedFolderItems = [];
    private readonly ObservableCollection<DriveShareItem> sharedDriveItems = [];

    private GuestToolsServer EnsureGuestToolsServer()
    {
        guestToolsServer ??= new GuestToolsServer();
        return guestToolsServer;
    }

    private void DisposeGuestToolsServer()
    {
        var server = guestToolsServer;
        guestToolsServer = null;
        if (server is null) return;
        try {
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        } catch {
            // Best-effort shutdown on window close.
        }
    }

    private void ResetGuestToolsState()
    {
        syncingGuestToolsUi = true;
        try {
            if (SharedFoldersList is not null && SharedFoldersList.ItemsSource is null) {
                SharedFoldersList.ItemsSource = sharedFolderItems;
            }
            if (SharedDrivesList is not null && SharedDrivesList.ItemsSource is null) {
                SharedDrivesList.ItemsSource = sharedDriveItems;
            }
            sharedFolderItems.Clear();
            sharedDriveItems.Clear();
            if (CpuTopologySummary is not null) CpuTopologySummary.Text = "";
            if (MemoryHint is not null) MemoryHint.Text = "";
            if (GuestToolsStatus is not null) GuestToolsStatus.Text = "";
            if (Arm64ArchStatus is not null) Arm64ArchStatus.Text = "";
            if (Arm64AppsCombo is not null) { Arm64AppsCombo.ItemsSource = null; Arm64AppsCombo.Text = ""; }
            if (CpuPinMask is not null) { CpuPinMask.Text = ""; CpuPinMask.IsEnabled = false; }
            if (CpuPinMode is not null && CpuPinMode.Items.Count > 0) CpuPinMode.SelectedIndex = 0;
            if (DisableEcoQosCheck is not null) DisableEcoQosCheck.IsChecked = true;
        } finally {
            syncingGuestToolsUi = false;
        }
    }

    private void ApplyGuestToolsState(bool reloadUserControls)
    {
        if (latest.ValueKind != JsonValueKind.Object) return;

        // 1. CPU topology & affinity summary
        if (latest.TryGetProperty("host_topology", out var topoEl) && CpuTopologySummary is not null) {
            int pCnt = topoEl.TryGetProperty("p_count", out var pP) ? pP.GetInt32() : 0;
            int eCnt = topoEl.TryGetProperty("e_count", out var pE) ? pE.GetInt32() : 0;
            int lpeCnt = topoEl.TryGetProperty("lpe_count", out var pL) ? pL.GetInt32() : 0;
            bool hybrid = topoEl.TryGetProperty("is_hybrid", out var pH) && pH.GetBoolean();
            string resolvedMask = latest.TryGetProperty("cpu_pinning", out var pinEl) &&
                                  pinEl.TryGetProperty("resolved_mask", out var rm)
                ? rm.GetString() ?? "0x0"
                : "0x0";
            CpuTopologySummary.Text = hybrid
                ? UiText.Format($"ハイブリッド CPU: P {pCnt} / E {eCnt} / LP-E {lpeCnt} · 適用マスク: {resolvedMask}")
                : UiText.Format($"均一 CPU: {pCnt} 論理コア · 適用マスク: {resolvedMask}");

            if (reloadUserControls && CpuPinMode is not null && pinEl.ValueKind == JsonValueKind.Object) {
                syncingGuestToolsUi = true;
                try {
                    string mode = pinEl.TryGetProperty("mode", out var mp) ? mp.GetString() ?? "auto" : "auto";
                    string mask = pinEl.TryGetProperty("mask", out var msk) ? msk.GetString() ?? "" : "";
                    bool eco = !pinEl.TryGetProperty("disable_ecoqos", out var ep) || ep.GetBoolean();
                    CpuPinMode.SelectedValue = mode;
                    if (CpuPinMode.SelectedItem is null && CpuPinMode.Items.Count > 0) CpuPinMode.SelectedIndex = 0;
                    if (CpuPinMask is not null) {
                        CpuPinMask.Text = mask;
                        CpuPinMask.IsEnabled = string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase);
                    }
                    if (DisableEcoQosCheck is not null) DisableEcoQosCheck.IsChecked = eco;
                } finally {
                    syncingGuestToolsUi = false;
                }
            }
        }

        // 2. Host memory headroom & recommended limit hint
        if (latest.TryGetProperty("host_memory", out var memEl) && MemoryHint is not null) {
            int availCommit = memEl.TryGetProperty("avail_commit_mib", out var ac) ? ac.GetInt32() : 0;
            int rec = memEl.TryGetProperty("recommended_mib", out var rc) ? rc.GetInt32() : 4096;
            MemoryHint.Text = UiText.Format($"現在の空きコミット: {availCommit:N0} MiB · 推奨上限: {rec:N0} MiB");
        }

        // 3. Register active VM with loopback HTTP + WebDAV GuestToolsServer
        var folders = new List<GuestToolsServer.SharedFolderConfig>();
        if (latest.TryGetProperty("shared_folders", out var sfEl) && sfEl.ValueKind == JsonValueKind.Array) {
            foreach (var item in sfEl.EnumerateArray()) {
                string name = item.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                string path = item.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
                bool ro = item.TryGetProperty("read_only", out var rp) && rp.GetBoolean();
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path)) {
                    folders.Add(new GuestToolsServer.SharedFolderConfig(name, path, ro));
                }
            }
        }
        var drives = new List<GuestToolsServer.SharedDriveConfig>();
        if (latest.TryGetProperty("shared_drives", out var sdEl) && sdEl.ValueKind == JsonValueKind.Array) {
            foreach (var item in sdEl.EnumerateArray()) {
                string name = item.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                string guid = item.TryGetProperty("volume_guid", out var gp) ? gp.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(guid)) {
                    drives.Add(new GuestToolsServer.SharedDriveConfig(name, guid));
                }
            }
        }

        string vmId = latest.TryGetProperty("vm_id", out var idEl) ? idEl.GetString() ?? "" : "";
        if (HasVm && !string.IsNullOrWhiteSpace(vmId)) {
            var server = EnsureGuestToolsServer();
            server.RegisterVm(new GuestToolsServer.VmShareRegistration(vmId, VmDirectory, folders, drives));
            if (GuestToolsStatus is not null) {
                string netMode = latest.TryGetProperty("network", out var nm) ? nm.GetString() ?? "nat" : "nat";
                GuestToolsStatus.Text = netMode == "nat"
                    ? UiText.Format($"待ち受け中: http://127.0.0.1:{server.Port}（ゲスト接続先 10.0.2.2）· フォルダー {folders.Count} / ドライブ {drives.Count}")
                    : UiText.Format($"待ち受け中: http://127.0.0.1:{server.Port}（ゲスト自動連携は NAT モードで有効）· フォルダー {folders.Count}");
            }
        }
        UpdateArm64DefaultStatus();

        if (reloadUserControls) {
            syncingGuestToolsUi = true;
            try {
                if (SharedFoldersList is not null && SharedFoldersList.ItemsSource is null) {
                    SharedFoldersList.ItemsSource = sharedFolderItems;
                }
                if (SharedDrivesList is not null && SharedDrivesList.ItemsSource is null) {
                    SharedDrivesList.ItemsSource = sharedDriveItems;
                }
                sharedFolderItems.Clear();
                string roTag = UiText.T("読み取り専用");
                string rwTag = UiText.T("読み書き可");
                foreach (var f in folders) {
                    sharedFolderItems.Add(new ShareFolderListItem(f.Name, f.Path, f.ReadOnly, f.ReadOnly ? roTag : rwTag));
                }

                sharedDriveItems.Clear();
                var configuredGuids = new HashSet<string>(drives.Select(d => d.VolumeGuid), StringComparer.OrdinalIgnoreCase);
                var configuredLetters = new HashSet<string>(drives.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
                if (latest.TryGetProperty("host_drives", out var hdEl) && hdEl.ValueKind == JsonValueKind.Array) {
                    foreach (var d in hdEl.EnumerateArray()) {
                        string letter = d.TryGetProperty("letter", out var lp) ? lp.GetString() ?? "" : "";
                        string guid = d.TryGetProperty("volume_guid", out var gp) ? gp.GetString() ?? "" : "";
                        string label = d.TryGetProperty("label", out var lbp) ? lbp.GetString() ?? "" : "";
                        string fmt = d.TryGetProperty("drive_format", out var fp) ? fp.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(letter)) continue;
                        string display = string.IsNullOrWhiteSpace(label)
                            ? $"{letter}:\\ ({fmt})"
                            : $"{letter}:\\ {label} ({fmt})";
                        bool isChecked = configuredGuids.Contains(guid) || configuredLetters.Contains(letter);
                        sharedDriveItems.Add(new DriveShareItem(letter, display, isChecked));
                    }
                }
            } finally {
                syncingGuestToolsUi = false;
            }
        }
    }

    private void UpdateGuestToolsControls()
    {
        if (ApplyCpuPinButton is not null) ApplyCpuPinButton.IsEnabled = CanOperate("SetCpuPinning");
        if (SaveSharingButton is not null) SaveSharingButton.IsEnabled = CanOperate("SetSharing");
        if (AddShareFolderButton is not null) AddShareFolderButton.IsEnabled = CanOperate("SetSharing");
        bool canDeploy = CanOperate("DeployGuestTools");
        if (DeployGuestToolsButton is not null) DeployGuestToolsButton.IsEnabled = canDeploy;
        if (SettingDeployGuestToolsButton is not null) SettingDeployGuestToolsButton.IsEnabled = canDeploy;
        bool canHao = CanOperate("GetHaoStatus");
        if (RefreshArm64StatusButton is not null) RefreshArm64StatusButton.IsEnabled = canHao;
        if (PrepareArm64Button is not null) PrepareArm64Button.IsEnabled = CanOperate("PrepareArm64App");
        if (RunArm64Button is not null) RunArm64Button.IsEnabled = CanOperate("RunArm64App");
        if (Arm64AppsCombo is not null) Arm64AppsCombo.IsEnabled = canHao;
    }

    private void UpdateArm64DefaultStatus()
    {
        if (Arm64ArchStatus is null || latest.ValueKind != JsonValueKind.Object) return;
        if (!string.IsNullOrWhiteSpace(Arm64ArchStatus.Text)) return;
        bool isGg = (latest.TryGetProperty("golden_gate_profile", out var gg) && gg.ValueKind == JsonValueKind.True) ||
                    (latest.TryGetProperty("rom", out var rm) && (rm.GetString() ?? "").EndsWith("ReimsGraphics.rom", StringComparison.OrdinalIgnoreCase));
        Arm64ArchStatus.Text = isGg
            ? UiText.T("x86_64 + ARM64 (Hao) · 「状態確認」でゲスト内の ARM64 アプリを検出します")
            : UiText.T("x86_64 · Golden Gate 構成時のみ ARM64 実行に対応します");
    }

    internal static (string Summary, string[] AppPaths) ParseHaoStatusSummary(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        bool available = root.TryGetProperty("available", out var av) && av.ValueKind == JsonValueKind.True;
        string arch = root.TryGetProperty("arch_label", out var al) ? al.GetString() ?? (available ? "x86_64 + ARM64 (Hao)" : "x86_64") : (available ? "x86_64 + ARM64 (Hao)" : "x86_64");
        var paths = new List<string>();
        int armOnlyCount = 0, preparedCount = 0;
        if (root.TryGetProperty("arm64_apps", out var arr) && arr.ValueKind == JsonValueKind.Array) {
            foreach (var item in arr.EnumerateArray()) {
                string? path = item.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(path);
                if (item.TryGetProperty("arm64_only", out var ao) && ao.ValueKind == JsonValueKind.True) armOnlyCount++;
                if (item.TryGetProperty("prepared", out var pr) && pr.ValueKind == JsonValueKind.True) preparedCount++;
            }
        }
        string summary = available
            ? UiText.Format($"{arch} · ARM64 専用 {armOnlyCount} 件 / 準備済み {preparedCount} 件")
            : UiText.Format($"{arch} · Hao ツール未検出（Golden Gate 環境で有効）");
        return (summary, [.. paths]);
    }

    private async void RefreshArm64StatusClick(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("GetHaoStatus")) return;
        try {
            string json = await Execute("GetHaoStatus", []);
            var (summary, paths) = ParseHaoStatusSummary(json);
            if (Arm64ArchStatus is not null) Arm64ArchStatus.Text = summary;
            if (Arm64AppsCombo is not null) {
                string prev = Arm64AppsCombo.Text;
                Arm64AppsCombo.ItemsSource = paths;
                if (!string.IsNullOrWhiteSpace(prev)) Arm64AppsCombo.Text = prev;
                else if (paths.Length > 0) Arm64AppsCombo.Text = paths[0];
            }
            AppendLog($"[{DateTime.Now:HH:mm:ss}] Hao status: {summary}\n");
        } catch (Exception error) { ShowError(error.Message); }
    }

    private async void PrepareArm64AppClick(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("PrepareArm64App")) return;
        string appPath = Arm64AppsCombo?.Text.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(appPath)) {
            ShowError(UiText.T("ゲスト上の macOS .app パスを入力するか、「状態確認」から選択してください（例: /Applications/Sample.app）。"));
            return;
        }
        await Operate("PrepareArm64App", ["-AppPath", appPath]);
    }

    private async void RunArm64AppClick(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("RunArm64App")) return;
        string appPath = Arm64AppsCombo?.Text.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(appPath)) {
            ShowError(UiText.T("ゲスト上の macOS .app パスを入力するか、「状態確認」から選択してください（例: /Applications/Sample.app）。"));
            return;
        }
        await Operate("RunArm64App", ["-AppPath", appPath]);
    }

    private void OpenSharingSettingsClick(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !HasVm) return;
        Tabs.SelectedIndex = 3;
        SettingsSectionNav.SelectedIndex = 0;
        SyncNavigation();
        UpdatePowerControls();
        SharingSettingsCard?.BringIntoView();
    }

    private void CpuPinModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingGuestToolsUi || CpuPinMode is null || CpuPinMask is null) return;
        string mode = (CpuPinMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        CpuPinMask.IsEnabled = string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase);
    }

    private async void ApplyCpuPinningClick(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("SetCpuPinning")) return;
        string mode = (CpuPinMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        string mask = CpuPinMask?.Text.Trim() ?? "";
        var args = new List<string> { "-Mode", mode };
        if (mask.Length > 0) {
            args.Add("-Mask");
            args.Add(mask);
        }
        if (DisableEcoQosCheck?.IsChecked == false) {
            args.Add("-AllowEcoQos");
        }
        loadedHardware = false;
        await Operate("SetCpuPinning", [.. args]);
    }

    private void BrowseShareFolderClick(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !CanOperate("SetSharing")) return;
        var dialog = new OpenFolderDialog { Title = UiText.T("macOS と共有するホストフォルダーを選択") };
        if (dialog.ShowDialog(this) != true) return;
        NewSharePath.Text = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(NewShareName.Text)) {
            string leaf = Path.GetFileName(dialog.FolderName.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(leaf)) NewShareName.Text = leaf;
        }
    }

    private void AddShareFolderClick(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !CanOperate("SetSharing")) return;
        string name = NewShareName.Text.Trim();
        string path = NewSharePath.Text.Trim();
        if (string.IsNullOrEmpty(name) || name is "." or ".." || string.Equals(name, "drives", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOfAny(['\\', '/', ':']) >= 0) {
            InvalidField(NewShareName, UiText.T("共有名は \"drives\" 以外のフォルダー名（記号 \\ / : 不可）で入力してください。"));
            return;
        }
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) {
            InvalidField(NewSharePath, UiText.T("存在するホストフォルダーを選択してください。"));
            return;
        }
        if (sharedFolderItems.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) {
            InvalidField(NewShareName, UiText.T("同じ共有名が既に登録されています。"));
            return;
        }
        if (SharedFoldersList.ItemsSource is null) SharedFoldersList.ItemsSource = sharedFolderItems;
        bool ro = NewShareReadOnly.IsChecked == true;
        sharedFolderItems.Add(new ShareFolderListItem(name, Path.GetFullPath(path), ro, ro ? UiText.T("読み取り専用") : UiText.T("読み書き可")));
        NewShareName.Clear();
        NewSharePath.Clear();
    }

    private void RemoveShareFolderClick(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !CanOperate("SetSharing")) return;
        if (sender is not Button { Tag: string name }) return;
        var item = sharedFolderItems.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (item is not null) sharedFolderItems.Remove(item);
    }

    private async void SaveSharingClick(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("SetSharing")) return;
        var payload = new JsonObject {
            ["folders"] = new JsonArray(sharedFolderItems.Select(f => (JsonNode)new JsonObject {
                ["name"] = f.Name,
                ["path"] = f.Path,
                ["read_only"] = f.ReadOnly
            }).ToArray()),
            ["drives"] = new JsonArray(sharedDriveItems.Where(d => d.IsChecked).Select(d => (JsonNode)JsonValue.Create(d.Letter)!).ToArray())
        }.ToJsonString();
        loadedHardware = false;
        if (await Operate("SetSharing", [], elevate: false, input: payload)) {
            ShowSettingsSaved(UiText.T("WebDAV 共有設定を保存しました。"));
        }
    }

    private async void DeployGuestToolsClick(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("DeployGuestTools")) return;
        if (latest.ValueKind != JsonValueKind.Object) return;
        string netMode = latest.TryGetProperty("network", out var nm) ? nm.GetString() ?? "nat" : "nat";
        string vmId = latest.TryGetProperty("vm_id", out var idEl) ? idEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(vmId)) {
            ShowError(UiText.T("VM 識別子が取得できません。状態更新後に再試行してください。"));
            return;
        }
        JsonObject payloadObj;
        if (netMode == "nat") {
            var server = EnsureGuestToolsServer();
            var mounts = new List<string>();
            mounts.AddRange(sharedFolderItems.Select(f => f.Name));
            mounts.AddRange(sharedDriveItems.Where(d => d.IsChecked).Select(d => $"drives/{d.Letter}"));
            payloadObj = new JsonObject {
                ["url"] = $"http://10.0.2.2:{server.Port}",
                ["token"] = server.Token,
                ["vm_id"] = vmId,
                ["mount_paths"] = new JsonArray(mounts.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray())
            };
        } else {
            payloadObj = new JsonObject {
                ["url"] = "",
                ["token"] = "",
                ["vm_id"] = vmId,
                ["mount_paths"] = new JsonArray()
            };
        }
        bool ok = await Operate("DeployGuestTools", [], elevate: false, input: payloadObj.ToJsonString());
        if (ok && netMode != "nat") {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] " + UiText.T("ブリッジ構成のため Hao ARM64 ウォッチャーのみ導入しました（クリップボード / WebDAV 共有は NAT モードで有効）。") + "\n");
        }
    }
}
