#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Root,
    [string]$Qemu,
    [string]$ToolsRoot,
    [string]$VmDirectory,
    [ValidateSet('Status','GetPrerequisites','GetNetworkUplinks','GetWifiMacNat','InstallWifiDriver','PrepareWifi','DisableWifi','HideHostCursor','ShowHostCursor','EnableCursorAid','DisableCursorAid','MoveCursorToMainDisplay','MoveCursorToExtendedDisplay','LightenExtendedDisplay','RestoreExtendedDisplay','Setup','ImportDisk','GetIdentity','SetIdentity','PrepareUpdates','ListUsb','InstallUsbDk','AttachUsb','DetachUsb','ResetIphoneUsb','BuildEngine','EnableWhpx','Start','PowerOff','Restart','Exit','ForceExit','Pause','Resume','SnapshotCreate','SnapshotRestore','GenerateIdentity','EnableAppleAccount','DisableAppleAccount','ApplyBootProfile','EnableGoldenGateProfile','DisableGoldenGateProfile','EnableGuestBridge','DisableGuestBridge','SetResolution','ApplyResolution','SetNetwork','SetHardware','ExpandDisk','OptimizeDisk','CreateBridge','RemoveBridge','InstallTap','Pair','CollectLogs')][string]$Action = 'Status',
    [string]$DiskPath,
    [ValidateRange(0,255)][int]$UsbBus, [ValidateRange(1,127)][int]$UsbAddress = 1,
    [string]$UsbId, [string]$UsbResultPath,
    [string]$Iso,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$')][string]$Name,
    [ValidateSet('1280x720','1920x1080','2560x1440','3840x2160')][string]$Resolution = '1920x1080',
    [ValidateSet('nat','bridge')][string]$Network = 'nat',
    [string]$Adapter, [string]$PhysicalAdapter, [string]$Installer,
    [ValidatePattern('^[a-z_][a-z0-9_-]*$')][string]$User,
    [string]$GuestHost, [string]$Fingerprint,
    [ValidateRange(1,64)][int]$Cpus = 8,
    [ValidateRange(4096,131072)][int]$MemoryMiB = 8192,
    [ValidateRange(64,2048)][int]$DiskGiB = 128,
    [ValidateSet('none','dsound')][string]$Audio = 'none',
    [switch]$Microphone,
    [ValidateSet('winusb','usbdk')][string]$UsbBackend = 'winusb',
    [switch]$WithInstaller,
    [switch]$PreserveNetwork,
    [switch]$GoldenGateProfile,
    [Alias('AcceptDriverTerms')][switch]$AcceptPacketFilterTerms
)
$ErrorActionPreference='Stop'
$PSStyle.OutputRendering='PlainText'
# GUI pipes use UTF-8 regardless of the Windows console code page.
$OutputEncoding=[Text.UTF8Encoding]::new($false)
[Console]::InputEncoding=$OutputEncoding
[Console]::OutputEncoding=$OutputEncoding
$usbResultSupplied=$PSBoundParameters.ContainsKey('UsbResultPath')
if ($ToolsRoot) { $env:REIMS_MANAGER_TOOLS_ROOT = [IO.Path]::GetFullPath($ToolsRoot) }
if ($Action -eq 'GetWifiMacNat' -and !$VmDirectory) {
    . "$PSScriptRoot/wifi-macnat.ps1"
    Get-ReimsWifiStatus '' | ConvertTo-Json -Depth 6 -Compress
    return
}
if ($Action -eq 'InstallWifiDriver' -and !$VmDirectory) {
    function Assert-Administrator {
        if(!([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Administrator required.'}
    }
    . "$PSScriptRoot/wifi-macnat.ps1"
    . "$PSScriptRoot/wifi-driver.ps1"
    Install-ReimsWifiDriver $Root ([bool]$AcceptPacketFilterTerms) | ConvertTo-Json -Depth 5 -Compress
    return
}
if ($Action -eq 'GetNetworkUplinks') {
    . "$PSScriptRoot/network-uplinks.ps1"
    Get-ReimsNetworkInventory | ConvertTo-Json -Depth 5 -Compress
    return
}
if ($Action -eq 'GetPrerequisites') {
    . "$PSScriptRoot/host-prerequisites.ps1"
    Get-ReimsPrerequisites $Root $ToolsRoot $Cpus $MemoryMiB | ConvertTo-Json -Depth 6 -Compress
    return
}
if ($Action -eq 'EnableWhpx') {
    # Host onboarding does not require a selected VM or create developer caches.
    & "$PSScriptRoot/enable-whpx.ps1"
    return
}
if ($Action -eq 'InstallUsbDk' -and !$VmDirectory) {
    $cache=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ReimsManager/support'
    $usbInstallArguments=@{CacheDirectory=$cache}
    if ($usbResultSupplied) { $usbInstallArguments.ResultPath=$UsbResultPath }
    & "$PSScriptRoot/install-usbdk.ps1" @usbInstallArguments
    return
}
if ($Action -eq 'InstallTap' -and !$VmDirectory) {
    & "$PSScriptRoot/install-tap.ps1" -Installer $Installer -Adapter $Adapter
    return
}
if ($Action -eq 'Setup') {
    . "$PSScriptRoot/engine-package.ps1"
    if (!(Read-ReimsEngine $Root)) { throw '先に Manager から対応エンジンをセットアップしてください。' }
}
$env:REIMS_PROJECT_ROOT_OVERRIDE = [IO.Path]::GetFullPath($Root)
if ($ToolsRoot) { $env:REIMS_MANAGER_TOOLS_ROOT = [IO.Path]::GetFullPath($ToolsRoot) }
$env:REIMS_VM_ROOT_OVERRIDE = if ($VmDirectory) { [IO.Path]::GetFullPath($VmDirectory) } else { '' }
. "$PSScriptRoot/start.ps1" -FunctionsOnly
. "$PSScriptRoot/network-uplinks.ps1"

function Select-ReimsGuestScopedAddress($Addresses,[guid]$TapId,$Interfaces) {
    $matched=@($Interfaces | Where-Object {
        $id=[guid]::Empty
        [guid]::TryParse($_.Id,[ref]$id) -and $id -eq $TapId
    })
    if($matched.Count -ne 1){throw '設定された TAP インターフェースを一意に確認できません。'}
    $index=$matched[0].GetIPProperties().GetIPv6Properties().Index
    if($index -le 0){throw '設定された TAP の IPv6 インターフェース番号を確認できません。'}
    $candidates=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($address in $Addresses){
        if($address.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetworkV6 -and $address.IsIPv6LinkLocal -and $address.ScopeId -eq $index){
            [void]$candidates.Add($address.ToString())
        }
    }
    if($candidates.Count -gt 1){throw '設定された TAP に複数の macOS リンクローカルアドレスがあります。接続先を一意に確認できません。'}
    foreach($candidate in $candidates){return $candidate}
    return $null
}

function Resolve-ReimsGuestScopedAddress([string]$Name,[guid]$TapId) {
    $interfaces=[Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()
    $task=[Net.Dns]::GetHostAddressesAsync($Name)
    if(!$task.Wait(5000)){throw 'macOS の接続先の名前解決が5秒以内に完了しませんでした。'}
    Select-ReimsGuestScopedAddress ($task.GetAwaiter().GetResult()) $TapId $interfaces
}

function Get-GuestEndpoint($Config) {
    $mode=Get-ReimsNetworkMode $Config
    if ($mode -eq 'nat') { return @{host='127.0.0.1';port=$Config.ssh_port} }
    if ($Config.network.guest_host -notmatch '^[A-Za-z0-9][A-Za-z0-9.:-]*$') { throw 'ブリッジの macOS IP アドレスを設定してください。' }
    $hostName=$Config.network.guest_host;$literal=$null;$tapId=[guid]::Empty
    if($mode -ceq 'bridge' -and ![Net.IPAddress]::TryParse($hostName,[ref]$literal) -and $Config.network.PSObject.Properties['forwarder'] -and
        $Config.network.forwarder -cin @('macnat','macnat-ipv4') -and $Config.network.PSObject.Properties['tap_id'] -and
        $Config.network.tap_id -is [string] -and
        [guid]::TryParse([string]$Config.network.tap_id,[ref]$tapId) -and $tapId -ne [guid]::Empty){
        $scoped=Resolve-ReimsGuestScopedAddress $hostName $tapId
        if($scoped){$hostName=$scoped}
    }
    return @{host=$hostName;port=22}
}

function Invoke-GuestControl([string]$Operation, [string]$Command, [string]$InputJson) {
    $runtime = Get-ReimsRuntime
    if (!$runtime -or !(Get-ReimsVmProcess $runtime)) { throw 'VM は停止しています。' }
    $state = (Invoke-ReimsQmp $runtime 'query-status').status
    if ($state -eq 'shutdown' -and $Operation -eq '-h') { 'macOS は電源オフ済みです。'; return }
    if ($state -ne 'running') { throw "VM は $state です。電源操作の前に再開してください。" }
    $guestPath = Join-Path $VmRoot 'state/guest.json'
    $setupPath = Join-Path $VmRoot 'state/setup.json'
    $account = if (Test-Path $guestPath) { (Get-Content $guestPath -Raw | ConvertFrom-Json).user }
        elseif (Test-Path $setupPath) { (Get-Content $setupPath -Raw | ConvertFrom-Json).account_name }
        else { throw 'macOS で ReimsTools の setup.command を実行し、接続タブでペアリングしてください。' }
    if ($account -notmatch '^[a-z_][a-z0-9_-]*$') { throw 'Invalid guest account name.' }
    $key = Join-Path $VmRoot 'state/ssh/id_ed25519'
    $known = Join-Path $VmRoot 'state/known_hosts'
    if (!(Test-Path $key) -or !(Test-Path $known)) { throw 'SSH キーとホスト鍵が未設定です。' }
    $endpoint = Get-GuestEndpoint (Get-ReimsVmConfig)
    $guest = if (Test-Path $guestPath) { Get-Content $guestPath -Raw | ConvertFrom-Json } else { $null }
    $alias = if ($guest -and $guest.PSObject.Properties['host_key_alias']) { @('-o', "HostKeyAlias=$($guest.host_key_alias)") } else { @() }
    $inputSupplied = $PSBoundParameters.ContainsKey('InputJson')
    if ($inputSupplied -and (!$Command -or [Text.Encoding]::UTF8.GetByteCount($InputJson) -gt 32MB)) { throw 'Invalid bounded guest input.' }
    $sshArguments = @('-F','NUL') + $(if($inputSupplied){@('-T')}else{@('-n')}) + @('-o','ConnectTimeout=5','-o','BatchMode=yes','-o','IdentitiesOnly=yes','-o','StrictHostKeyChecking=yes',
        '-o',(Get-ReimsSshKnownHostsOption $known),'-o','KexAlgorithms=curve25519-sha256') + $alias + @('-p',$endpoint.port,'-i',$key,
        "$account@$($endpoint.host)",$(if ($Command) {$Command} else {"sudo -n /sbin/shutdown $Operation now"}))
    $ssh = "$env:SystemRoot/System32/OpenSSH/ssh.exe"
    $output = @(if($inputSupplied){$InputJson | & $ssh @sshArguments 2>&1 | ForEach-Object ToString}else{& $ssh @sshArguments 2>&1 | ForEach-Object ToString})
    $exitCode = $LASTEXITCODE
    if ($Command) {
        if ($exitCode -ne 0) { throw "macOS の操作に失敗しました ($exitCode): $($output -join ' ')" }
        return $output -join "`n"
    }
    if ($Operation -eq '-h') {
        $deadline = [DateTime]::UtcNow.AddSeconds(180)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (!(Get-ReimsVmProcess $runtime) -or (Invoke-ReimsQmp $runtime 'query-status').status -eq 'shutdown') { 'macOS の電源オフを確認しました。'; return }
            Start-Sleep -Milliseconds 250
        }
    } elseif ($exitCode -eq 0 -or ($output -join "`n") -match '(?m)^Shutdown NOW!') {
        'macOS が再起動コマンドを受け付けました。'; return
    }
    throw "SSH 電源操作を確認できませんでした ($exitCode): $($output -join ' ')"
}

function Assert-Administrator {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'この操作には Windows の管理者権限が必要です。' }
}

. "$PSScriptRoot/manager-ports.ps1"

$managerMutation = $null
try {
    # Separate Manager processes must recheck runtime/config under the same lock.
    # Read-only status and diagnostics remain available during long operations.
    if ($Action -notin @('Status', 'GetIdentity', 'ListUsb', 'GetWifiMacNat', 'CollectLogs')) {
        $managerMutation = Enter-ReimsVmMutation
    }
if ($Action -eq 'Status') {
    $runtime = Get-ReimsRuntime
    $prepared = Test-Path (Join-Path $VmRoot 'state/config.json')
    $state = if ($prepared) { 'stopped' } else { 'unprepared' }
    if ($runtime -and (Get-ReimsVmProcess $runtime)) { $state = (Invoke-ReimsQmp $runtime 'query-status').status }
    $snapshots = @(& "$PSScriptRoot/snapshot.ps1" -Action List | ForEach-Object name)
    $config = if ($prepared) { Get-ReimsVmConfig } else { $null }
    $adapters = @(Get-NetAdapter | ForEach-Object { @{Name=[string]$_.Name; InterfaceDescription=[string]$_.InterfaceDescription; Status=[string]$_.Status; HardwareInterface=[bool]$_.HardwareInterface} })
    $taps = @(Get-ReimsTapAdapters | ForEach-Object Name)
    $connectInstaller = [bool]($config -and $config.PSObject.Properties['connect_installer'] -and $config.connect_installer)
    $installerAttached = $connectInstaller
    if ($runtime -and (Get-ReimsVmProcess $runtime)) {
        $launch = Get-Content -Raw (Join-Path $runtime.run_directory 'command.json') | ConvertFrom-Json
        $installerAttached = [bool]($launch.arguments | Where-Object { $_ -like 'id=installer,*' })
    }
    @{state=$state; prepared=$prepared; snapshots=$snapshots; taps=$taps; adapters=$adapters;
        runtime=$(if ($runtime -and (Get-ReimsVmProcess $runtime)) {$runtime} else {$null});
        vm_directory=$VmRoot;
        host_cursor_hidden=(Get-ReimsHostCursorHidden);
        microphone=[bool]($config -and $config.PSObject.Properties['microphone'] -and $config.microphone);
        usb_backend=$(if ($config -and $config.PSObject.Properties['usb_backend']) {$config.usb_backend} else {'winusb'});
        usb_backend_active=$(if ($runtime -and (Get-ReimsVmProcess $runtime) -and $runtime.PSObject.Properties['usb_backend']) {$runtime.usb_backend} else {$null});
        usb_usbdk_installed=[bool]((Test-Path -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\UsbDk') -and
            (Test-Path -LiteralPath "$env:SystemRoot/System32/UsbDkHelper.dll" -PathType Leaf));
        cpus=$(if ($config) {$config.cpus} else {8}); memory_mib=$(if ($config) {$config.memory_mib} else {8192});
        disk_gib=$(if ($config) {$config.disk_gib} else {128}); disk=$(if ($config) {$config.active_disk} else {''});
        audio=$(if ($config -and $config.PSObject.Properties['audio']) {$config.audio} else {'none'});
        connect_installer=$connectInstaller; with_installer=$installerAttached;
        network_adapter=$(if ($config -and $config.PSObject.Properties['network']) {$config.network.adapter} else {''});
        guest_host=$(if ($config -and $config.PSObject.Properties['network']) {$config.network.guest_host} else {''});
        network_uplink_id=$(if ($config -and $config.PSObject.Properties['network'] -and $config.network.PSObject.Properties['physical_adapter_id']) {$config.network.physical_adapter_id} else {''});
        resolution=$(if ($config) {$config.resolution} else {'1920x1080'});
        network=$(if ($config) {Get-ReimsNetworkMode $config} else {'nat'});
        network_forwarder=(Get-ReimsWifiStatus $VmRoot);
        iso=$(if ($config) {$config.iso} else {''})} | ConvertTo-Json -Depth 6 -Compress
    return
}
switch ($Action) {
    HideHostCursor {
        Set-ReimsHostCursor $true | Out-Null
        'ホストカーソルを隠す設定を QEMU と保存値に反映しました。UI キューで処理されます。'
    }
    ShowHostCursor {
        Set-ReimsHostCursor $false | Out-Null
        'ホストカーソルの非表示設定を解除しました。'
    }
    LightenExtendedDisplay {
        . "$PSScriptRoot/display-optimization.ps1"
        Invoke-ReimsDisplayOptimization 'lighten'
    }
    RestoreExtendedDisplay {
        . "$PSScriptRoot/display-optimization.ps1"
        Invoke-ReimsDisplayOptimization 'restore'
    }
    MoveCursorToMainDisplay {
        . "$PSScriptRoot/cursor-aid.ps1"
        Invoke-ReimsCursorAid 'move-main'
    }
    MoveCursorToExtendedDisplay {
        . "$PSScriptRoot/cursor-aid.ps1"
        Invoke-ReimsCursorAid 'move-extended'
    }
    EnableCursorAid {
        . "$PSScriptRoot/cursor-aid.ps1"
        Invoke-ReimsCursorAid 'enable'
    }
    DisableCursorAid {
        . "$PSScriptRoot/cursor-aid.ps1"
        Invoke-ReimsCursorAid 'disable'
    }
    GetWifiMacNat { Get-ReimsWifiStatus $VmRoot | ConvertTo-Json -Depth 6 -Compress }
    InstallWifiDriver {
        Assert-ReimsVmStopped
        . "$PSScriptRoot/wifi-driver.ps1"
        $result=Install-ReimsWifiDriver $Root ([bool]$AcceptPacketFilterTerms)
        Write-ReimsJson (Join-Path $VmRoot 'state/wifi-driver-install-result.json') $result
        $result | ConvertTo-Json -Depth 5 -Compress
    }
    PrepareWifi {
        try {
            . "$PSScriptRoot/wifi-driver.ps1"
            $result=Prepare-ReimsWifi $Root $Adapter $PhysicalAdapter $GuestHost ([bool]$AcceptPacketFilterTerms)
            Write-ReimsJson (Join-Path $VmRoot 'state/wifi-prepare-result.json') $result
            $result | ConvertTo-Json -Depth 6 -Compress
        } catch {
            $prepareError=$_
            $message=$prepareError.Exception.Message
            if($message.Length -gt 2048){
                $message=$message.Substring(0,2048)
                if([char]::IsHighSurrogate($message[$message.Length-1])){$message=$message.Substring(0,$message.Length-1)}
            }
            # Failure can follow a partial host change; this is not a rollback receipt.
            try {
                Write-ReimsJson (Join-Path $VmRoot 'state/wifi-prepare-result.json') @{schema=1;prepared=$false;configured=$false;restart_required=$false;error=$message}
            } catch { } # Preserve the operation's original failure if the receipt cannot be saved.
            throw $prepareError
        }
    }
    DisableWifi { Disable-ReimsWifiMacNat | ConvertTo-Json -Depth 6 -Compress }
    ImportDisk {
        Assert-ReimsVmStopped
        if (Test-Path (Join-Path $VmRoot 'state/config.json')) { throw '既存の VM に上書きせず、新しい VM を作成してください。' }
        $source = Get-Item -LiteralPath $DiskPath
        if ($source.PSIsContainer) { throw '仮想ディスクのファイルを選択してください。' }
        $tool = Get-ReimsTool 'qemu-img.exe'
        $info = (Invoke-ReimsTool $tool @('info','--output=json',$source.FullName)) -join "`n" | ConvertFrom-Json
        if ($info.format -notin @('qcow2','vmdk','raw') -or $info.'virtual-size' -le 0) { throw 'QCOW2、VMDK、RAW の仮想ディスクを選択してください。' }
        $disks = Join-Path $VmRoot 'disks'
        New-Item -ItemType Directory -Force -Path $disks | Out-Null
        $base = Join-Path $disks 'base.qcow2'; $active = Join-Path $disks 'current.qcow2'
        if ((Test-Path $base) -or (Test-Path "$base.partial") -or (Test-Path $active)) { throw '取り込み先には既にディスクがあります。新しい保存先を選択してください。' }
        $locked = [IO.File]::Open($source.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try { Invoke-ReimsTool $tool @('convert','-f',$info.format,'-O','qcow2',$source.FullName,"$base.partial") | Out-Null }
        finally { $locked.Dispose() }
        Invoke-ReimsTool $tool @('check','-q',"$base.partial") | Out-Null
        Move-Item -LiteralPath "$base.partial" -Destination $base
        Invoke-ReimsTool $tool @('create','-f','qcow2','-F','qcow2','-b',$base,$active) | Out-Null
        & "$PSScriptRoot/prepare-opencore.ps1" | Out-Null
        $oc = Get-Content -Raw (Join-Path $VmRoot 'state/opencore.json') | ConvertFrom-Json
        $vars = Join-Path $VmRoot 'firmware/OVMF_VARS.fd'
        Copy-Item -LiteralPath $oc.firmware_vars_template -Destination $vars
        $ports = Get-NewVmPorts
        $random = [Security.Cryptography.RandomNumberGenerator]::GetBytes(3)
        $config = @{
            schema=1;cpus=4;memory_mib=8192;resolution='1920x1080';disk_gib=[math]::Ceiling($info.'virtual-size'/1GB)
            cpu='Haswell-noTSX,stepping=3,vendor=GenuineIntel,+ssse3,+sse4.2,+popcnt,+avx,+avx2,+aes,+xsave,+xsaveopt,-arat,enforce'
            mac='52:54:00:'+(($random | ForEach-Object {$_.ToString('x2')}) -join ':');qmp_port=$ports[0];ssh_port=$ports[1]
            iso='';media_kind='cdrom';connect_installer=$false;base_disk=$base;active_disk=$active
            opencore=$oc.image;firmware_code=$oc.firmware_code;firmware_vars=$vars;audio='dsound';microphone=$false
            rom=Get-ReimsEnginePath 'rom' '.work/target/dist-vulkan/share/reims-vgpu/ReimsVgpu.rom'
        }
        Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        $ocParams = @{ GenerateIdentity = $true; Rebuild = $true }
        if ($GoldenGateProfile) { $ocParams.GoldenGateProfile = 'Enable' }
        & "$PSScriptRoot/prepare-opencore.ps1" @ocParams | Out-Null
        & "$PSScriptRoot/prepare-tools.ps1" | Out-Null
        if ($GoldenGateProfile) { 'ディスクのコピーを Golden Gate (Experimental) プロファイルで新しい VM に取り込みました。元のファイルは変更していません。' }
        else { 'ディスクのコピーを新しい VM に取り込みました。元のファイルは変更していません。' }
    }
    InstallUsbDk {
        $usbInstallArguments=@{}
        if ($usbResultSupplied) { $usbInstallArguments.ResultPath=$UsbResultPath }
        & "$PSScriptRoot/install-usbdk.ps1" @usbInstallArguments
    }
    ListUsb { ConvertTo-Json -InputObject @(Get-ReimsUsbDevices) -Depth 4 -Compress }
    AttachUsb {
        if (!$UsbId) { $UsbId=(Get-ReimsUsbDevices | Where-Object { $_.bus -eq $UsbBus -and $_.address -eq $UsbAddress } | Select-Object -First 1).id }
        Set-ReimsUsbSelection $UsbId $true
    }
    DetachUsb { Set-ReimsUsbSelection $UsbId $false }
    ResetIphoneUsb { Reset-ReimsIphoneUsbSelection $UsbId }
    PrepareUpdates { & "$PSScriptRoot/prepare-update-compatibility.ps1" }
    GetIdentity {
        $manifestPath = Join-Path $VmRoot 'state/opencore.json'
        if (!(Test-Path $manifestPath)) { throw '先に VM のセットアップを完了してください。' }
        $manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
        [void](Assert-ReimsArtifactPath $manifest.config)
        $reader = @'
import json,plistlib,sys
g=plistlib.load(open(sys.argv[1],'rb'))['PlatformInfo']['Generic']
print(json.dumps(dict(model=g['SystemProductName'],serial=g['SystemSerialNumber'],mlb=g['MLB'],uuid=g['SystemUUID'],rom=g['ROM'].hex())))
'@
        $reader | & (Get-ReimsTool 'python.exe') -X utf8 - $manifest.config
        if ($LASTEXITCODE -ne 0) { throw '識別情報を読み込めません。' }
    }
    SetIdentity {
        Assert-ReimsVmStopped
        $temporary = Join-Path $ReimsWorkRoot ('tmp/identity-' + [guid]::NewGuid() + '.json')
        try {
            $json = [Console]::In.ReadToEnd()
            if ($json.Length -gt 4096) { throw 'Identity data is too large.' }
            [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
            & "$PSScriptRoot/prepare-opencore.ps1" -IdentityFile $temporary -Rebuild | Out-Null
            '識別情報を保存しました。次回起動時に適用します。'
        } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
    }
    BuildEngine {
        Assert-ReimsVmStopped
        if (!(Test-Path (Join-Path $ProjectRoot 'Cargo.toml')) -or (Test-Path (Join-Path $ProjectRoot '.git') -PathType Leaf)) { throw '本体リポジトリの通常のチェックアウトを選択してください。' }
        & "$PSScriptRoot/bootstrap.ps1"
        & "$PSScriptRoot/build.ps1"
    }
    Setup {
        . "$PSScriptRoot/setup.ps1"
        Invoke-ReimsVmSetup $Iso $DiskGiB $Cpus $MemoryMiB
    }
    Start { & "$PSScriptRoot/start.ps1" -Qemu $Qemu -WithoutInstaller:(!$WithInstaller) }
    PowerOff { Invoke-GuestControl '-h'; & "$PSScriptRoot/stop.ps1" }
    Restart { Invoke-GuestControl '-r' }
    Exit {
        $runtime = Get-ReimsRuntime
        if ($runtime -and (Get-ReimsVmProcess $runtime) -and (Invoke-ReimsQmp $runtime 'query-status').status -ne 'shutdown') { Invoke-GuestControl '-h' }
        & "$PSScriptRoot/stop.ps1" -Exit
    }
    ForceExit { & "$PSScriptRoot/stop.ps1" -Force }
    Pause { & "$PSScriptRoot/qmp.ps1" -Command stop }
    Resume {
        $runtime=Get-ReimsRuntime
        $command=if ((Invoke-ReimsQmp $runtime query-status).status -eq 'suspended') {'system_wakeup'} else {'cont'}
        Invoke-ReimsQmp $runtime $command | Out-Null
    }
    SnapshotCreate { & "$PSScriptRoot/snapshot.ps1" -Action Create -Name $Name }
    SnapshotRestore { & "$PSScriptRoot/snapshot.ps1" -Action Restore -Name $Name }
    EnableGuestBridge { & "$PSScriptRoot/prepare-guest-bridge.ps1" -Mode Enable }
    DisableGuestBridge { & "$PSScriptRoot/prepare-guest-bridge.ps1" -Mode Disable }
    ApplyBootProfile { & "$PSScriptRoot/prepare-opencore.ps1" -ApplyBootProfile -Rebuild }
    EnableGoldenGateProfile { & "$PSScriptRoot/prepare-opencore.ps1" -GoldenGateProfile Enable -Rebuild }
    DisableGoldenGateProfile { & "$PSScriptRoot/prepare-opencore.ps1" -GoldenGateProfile Disable -Rebuild }
    GenerateIdentity { & "$PSScriptRoot/prepare-opencore.ps1" -GenerateIdentity -Rebuild }
    EnableAppleAccount { & "$PSScriptRoot/prepare-opencore.ps1" -AppleAccountCompatibility Enable -Rebuild }
    DisableAppleAccount { & "$PSScriptRoot/prepare-opencore.ps1" -AppleAccountCompatibility Disable -Rebuild }
    SetResolution {
        Assert-ReimsVmStopped
        $config = Get-ReimsVmConfig
        $config.resolution = $Resolution
        Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        '解像度を保存しました。次回起動時に適用します。'
    }
    ApplyResolution {
        $js = Get-Content -Raw -LiteralPath "$PSScriptRoot/guest-display.js"
        [void](Get-ReimsVmConfig)
        $result = Invoke-GuestControl -Command "/usr/bin/osascript -l JavaScript - $Resolution <<'REIMS_DISPLAY'`n$js`nREIMS_DISPLAY"
        $confirmed = $result | ConvertFrom-Json -AsHashtable
        if ($confirmed -isnot [Collections.IDictionary] -or !$confirmed.Contains('display_applied') -or
            $confirmed.display_applied -isnot [string] -or $confirmed.display_applied -cne $Resolution) {
            throw 'macOS の解像度変更を確認できませんでした。起動時の設定は変更していません。'
        }
        try {
            # Reload after SSH so unrelated settings saved while it ran survive.
            $config = Get-ReimsVmConfig
            $config.resolution = $Resolution
            Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        } catch {
            throw "macOS の解像度は変更済みですが、次回起動用の設定を保存できませんでした。再試行してください。$($_.Exception.Message)"
        }
        $result
    }
    SetNetwork {
        Assert-ReimsVmStopped
        if ($Network -eq 'bridge' -and $Adapter -notin @(Get-ReimsTapAdapters | ForEach-Object Name)) { throw '実在する TAP-Windows アダプターを選択してください。' }
        if ($GuestHost -and $GuestHost -notmatch '^[A-Za-z0-9][A-Za-z0-9.:-]*$') { throw 'Invalid macOS IP / hostname.' }
        $config = Get-ReimsVmConfig
        $config | Add-Member -Force network (Get-ReimsSavedNetwork $config $Network $Adapter $GuestHost $PhysicalAdapter)
        Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        'ネットワーク設定を保存しました。次回起動時に適用します。'
    }
    SetHardware {
        Assert-ReimsVmStopped
        if ($PreserveNetwork -and @('Network','Adapter','PhysicalAdapter','GuestHost').Where({$PSBoundParameters.ContainsKey($_)}).Count) {
            throw 'PreserveNetwork cannot be combined with network change arguments.'
        }
        $savedConfig = Get-ReimsVmConfig
        Assert-ReimsUsbBackendChange $savedConfig $UsbBackend
        if ($MemoryMiB % 4 -ne 0) { throw 'メモリは 4 MiB 単位で指定してください。' }
        $hostInfo = Get-CimInstance Win32_ComputerSystem
        if ($Cpus -gt $hostInfo.NumberOfLogicalProcessors -or [long]$MemoryMiB * 1MB -ge $hostInfo.TotalPhysicalMemory) { throw 'ホストの CPU / メモリ容量以内で設定してください。' }
        if (!$PreserveNetwork) {
            if ($Network -eq 'bridge' -and $Adapter -notin @(Get-ReimsTapAdapters | ForEach-Object Name)) { throw 'TAP adapter not found.' }
            if ($GuestHost -and $GuestHost -notmatch '^[A-Za-z0-9][A-Za-z0-9.:-]*$') { throw 'Invalid guest address.' }
            $selectedNetwork=Get-ReimsSavedNetwork $savedConfig $Network $Adapter $GuestHost $PhysicalAdapter
        }
        if ($WithInstaller -and !$Iso) { throw 'インストーラーを接続する場合は ISO を選択してください。' }
        if ($Iso) { & "$PSScriptRoot/prepare-vm.ps1" -Iso $Iso | Out-Null }
        $config = Get-ReimsVmConfig
        # Empty input explicitly clears the remembered ISO instead of silently retaining it.
        $config.iso = $Iso
        $config.cpus = $Cpus; $config.memory_mib = $MemoryMiB; $config.resolution = $Resolution
        $config | Add-Member -Force audio $Audio
        $config | Add-Member -Force microphone ([bool]$Microphone)
        $config | Add-Member -Force usb_backend $UsbBackend
        $config | Add-Member -Force connect_installer ([bool]$WithInstaller)
        if (!$PreserveNetwork) { $config | Add-Member -Force network $selectedNetwork }
        Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        '仮想マシン設定を保存しました。次回起動に適用します。'
    }
    ExpandDisk {
        Assert-ReimsVmStopped
        $config = Get-ReimsVmConfig
        $tool = Get-ReimsTool 'qemu-img.exe'
        $info = (Invoke-ReimsTool $tool @('info','--output=json',$config.active_disk)) -join "`n" | ConvertFrom-Json
        if ([long]$DiskGiB * 1GB -le $info.'virtual-size') { throw '現在より大きな容量を指定してください。縮小は行いません。' }
        $next = Join-Path $VmRoot ('disks/' + [guid]::NewGuid() + '.qcow2')
        Invoke-ReimsTool $tool @('check','-q',$config.active_disk) | Out-Null
        Invoke-ReimsTool $tool @('create','-f','qcow2','-F','qcow2','-b',$config.active_disk,$next) | Out-Null
        Invoke-ReimsTool $tool @('resize',$next,"$($DiskGiB)G") | Out-Null
        $config.active_disk = $next; $config.disk_gib = $DiskGiB
        Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        '仮想ディスクを拡張しました。macOS の Disk Utility でも APFS 領域を拡張してください。以前のディスクは保持しています。'
    }
    OptimizeDisk {
        Assert-ReimsVmStopped
        $config = Get-ReimsVmConfig
        $tool = Get-ReimsTool 'qemu-img.exe'
        $next = Join-Path $VmRoot ('disks/' + [guid]::NewGuid() + '.qcow2')
        Invoke-ReimsTool $tool @('convert','-f','qcow2','-O','qcow2',$config.active_disk,"$next.partial") | Out-Null
        Invoke-ReimsTool $tool @('rebase','-f','qcow2','-b',$config.base_disk,'-F','qcow2',"$next.partial") | Out-Null
        Invoke-ReimsTool $tool @('check','-q',"$next.partial") | Out-Null
        Invoke-ReimsTool $tool @('compare','-f','qcow2','-F','qcow2',$config.active_disk,"$next.partial") | Out-Null
        Move-Item -LiteralPath "$next.partial" -Destination $next
        $config.active_disk = $next
        Write-ReimsJson (Join-Path $VmRoot 'state/config.json') $config
        'ディスク差分をまとめ、内容の一致を検証しました。以前のディスクとスナップショットは保持されています。'
    }
    CreateBridge {
        Assert-ReimsVmStopped
        Assert-Administrator
        $bridge=New-ReimsHostBridge $Adapter $PhysicalAdapter
        "Windows bridge created: $($bridge.bridge_id). Guest DHCP/LAN connectivity remains unverified; Wi-Fi depends on its driver and access point."
    }
    RemoveBridge {
        Assert-Administrator
        $removed=Remove-ReimsHostBridge
        "Owned Windows bridge removed: $($removed.bridge_id). VM network saved as NAT. Host DHCP/IP connectivity remains unverified."
    }
    InstallTap {
        Assert-ReimsVmStopped
        $tapJson=(& "$PSScriptRoot/install-tap.ps1" -Installer $Installer -Adapter $Adapter) -join "`n"
        $tapResult=$tapJson | ConvertFrom-Json -AsHashtable
        if ($tapResult -isnot [Collections.IDictionary] -or !$tapResult.Contains('schema') -or $tapResult.schema -ne 1) { throw 'Unexpected TAP result schema; no confirmed result was saved.' }
        Write-ReimsJson (Join-Path $VmRoot 'state/tap-install-result.json') $tapResult
        $tapJson
    }
    Pair {
        if (!$User -or $Fingerprint -notmatch '^SHA256:[A-Za-z0-9+/]{43}$') { throw 'macOS のユーザー名と setup.command が表示した SHA256 指紋を入力してください。' }
        $endpoint = Get-GuestEndpoint (Get-ReimsVmConfig)
        $scanner = Join-Path $MsysRoot 'usr/bin/ssh-keyscan.exe'
        $scan = @(& $scanner -T 5 -t ed25519 -p $endpoint.port $endpoint.host 2>$null | Where-Object { $_ -match '^[^#].* ssh-ed25519 ' })
        if ($LASTEXITCODE -ne 0 -or $scan.Count -ne 1) { throw 'macOS SSH ホスト鍵を取得できませんでした。' }
        $blob = [Convert]::FromBase64String(($scan[0] -split '\s+')[2])
        $actual = 'SHA256:' + [Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData($blob)).TrimEnd('=')
        if ($actual -cne $Fingerprint) { throw 'ホスト鍵の指紋が一致しません。保存しませんでした。' }
        $known = Join-Path $VmRoot 'state/known_hosts'
        $alias = 'reims-macos'
        $line = $alias + ' ssh-ed25519 ' + [Convert]::ToBase64String($blob)
        $lines = if (Test-Path $known) { @(Get-Content $known | Where-Object { $_ -notlike "$alias *" }) } else { @() }
        @($lines) + $line | Set-Content -LiteralPath $known -Encoding utf8NoBOM
        Write-ReimsJson (Join-Path $VmRoot 'state/guest.json') @{user=$User;host_key_alias=$alias}
        'SSH ホスト鍵を照合し、接続設定を保存しました。'
    }
    CollectLogs { & "$PSScriptRoot/collect-logs.ps1" -Screenshot }
}
} finally {
    if ($managerMutation) {
        $managerMutation.ReleaseMutex()
        $managerMutation.Dispose()
    }
}
