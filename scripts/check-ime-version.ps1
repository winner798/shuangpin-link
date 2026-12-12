# Read only. No input, clipboard, window titles, process names or paths are exported.
[CmdletBinding()]
param([switch]$AsJson)
$ErrorActionPreference = 'Stop'
$base = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
try {
    $key = $base.OpenSubKey('SOFTWARE\ShuangpinLink\IME')
    $root = if ($key) { $key.GetValue('InstallDir') }
} finally {
    if ($key) { $key.Dispose() }
    $base.Dispose()
}
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$expected = @{}
foreach ($name in 'ShuangpinIme64.dll','ShuangpinIme32.dll','ShuangpinImeServer.exe') {
    if (!$root) { continue }
    $file = Join-Path $root $name
    if ([IO.File]::Exists($file)) {
        $expected[$name] = [Diagnostics.FileVersionInfo]::GetVersionInfo($file).FileVersion
    }
}
$versions = @{}
$stale = 0
$unknown = 0
$unavailable = 0
foreach ($proc in [Diagnostics.Process]::GetProcesses()) {
    try {
        if ($proc.SessionId -ne $session) { continue }
        foreach ($mod in $proc.Modules) {
            $name = $mod.ModuleName
            if ($name -notin 'ShuangpinIme64.dll','ShuangpinIme32.dll','ShuangpinImeServer.exe') { continue }
            $version = $mod.FileVersionInfo.FileVersion
            if (!$version -or !$expected[$name]) { $unknown++; continue }
            if ($version -ne $expected[$name] -or $mod.FileName -ne (Join-Path $root $name)) { $stale++ }
            $id = "$name $version"
            $versions[$id] = 1 + [int]$versions[$id]
        }
    } catch {
        $unavailable++
    } finally {
        $proc.Dispose()
    }
}
$result = [ordered]@{
    Installed = $expected
    LoadedFiles = $versions
    DifferentComponents = $stale
    UnknownComponents = $unknown
    InaccessibleProcesses = $unavailable
}
if ($AsJson) { $result | ConvertTo-Json -Depth 3; return }
if (!$root) { Write-Output '未找到本机安装记录。'; return }
Write-Output '当前注册的组件版本'
$expected.GetEnumerator() | Sort-Object Name | Format-Table Name, Value
Write-Output '当前会话中已加载的组件文件版本与数量'
$versions.GetEnumerator() | Sort-Object Name | Format-Table Name, Value
if ($stale) {
    Write-Warning "有 $stale 个组件与安装目录或版本不符。保存工作后重开使用输入法的应用，仍有差异时可注销再登录。"
} else {
    Write-Output '已识别的组件中未发现版本或路径差异。'
}
Write-Output "无法识别的组件数 $unknown，无法检查的进程数 $unavailable。文件版本不能完全代表已映射到内存的版本。"
