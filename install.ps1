param([switch]$NoLaunch, [switch]$NoAutoStart)
$ErrorActionPreference = 'Stop'
$vaultSource = Join-Path $PSScriptRoot 'DesktopLayoutVault.exe'
if (!(Test-Path -LiteralPath $vaultSource)) {
    $vaultSource = Join-Path $PSScriptRoot 'release\DesktopLayoutVault-win-x64\DesktopLayoutVault.exe'
}
if (!(Test-Path -LiteralPath $vaultSource)) { throw '找不到程序文件，请在解压后的发布目录运行此脚本。' }
$vaultInstallDirectory = Join-Path $env:LOCALAPPDATA 'Programs\DesktopLayoutVault'
$vaultTarget = Join-Path $vaultInstallDirectory 'DesktopLayoutVault.exe'
New-Item -ItemType Directory -Path $vaultInstallDirectory -Force | Out-Null
$vaultSourceFull = [IO.Path]::GetFullPath($vaultSource)
$vaultTargetFull = [IO.Path]::GetFullPath($vaultTarget)
if ($vaultSourceFull -ne $vaultTargetFull) {
    $runningTargets = @(Get-Process -Name 'DesktopLayoutVault' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and ([IO.Path]::GetFullPath($_.Path) -ieq $vaultTargetFull) } catch { $false }
    })
    if ($runningTargets.Count -gt 0) {
        $exitProc = Start-Process -FilePath $vaultSourceFull -ArgumentList '--exit-running' -WindowStyle Hidden -Wait -PassThru
        foreach ($proc in $runningTargets) {
            try {
                if (!$proc.HasExited) { $proc.WaitForExit(5000) | Out-Null }
            } catch { }
        }
        $stillRunning = @($runningTargets | Where-Object { try { !$_.HasExited } catch { $false } })
        if ($exitProc.ExitCode -ne 0 -or $stillRunning.Count -gt 0) {
            throw '检测到“桌面布局保险箱”正在运行且无法自动退出（可能正在处理布局或版本较旧）。请先从托盘右键“退出”后重新运行 install.ps1。'
        }
        Start-Sleep -Milliseconds 250
    }
    Copy-Item -LiteralPath $vaultSource -Destination $vaultTarget -Force
}
$vaultReadme = Join-Path $PSScriptRoot '使用说明.md'
if (Test-Path -LiteralPath $vaultReadme) { Copy-Item -LiteralPath $vaultReadme -Destination (Join-Path $vaultInstallDirectory '使用说明.md') -Force }
$vaultDesktop = [Environment]::GetFolderPath('DesktopDirectory')
$vaultLink = Join-Path $vaultDesktop '桌面布局保险箱.lnk'
$vaultShell = New-Object -ComObject WScript.Shell
$vaultShortcut = $null
try {
    if (Test-Path -LiteralPath $vaultLink) {
        $existingShortcut = $vaultShell.CreateShortcut($vaultLink)
        try {
            if ([string]::IsNullOrWhiteSpace($existingShortcut.TargetPath) -or
                ([IO.Path]::GetFileName($existingShortcut.TargetPath) -ine 'DesktopLayoutVault.exe')) {
                throw '桌面存在同名的其他快捷方式，请先改名。'
            }
        } finally {
            [Runtime.InteropServices.Marshal]::ReleaseComObject($existingShortcut) | Out-Null
        }
    }
    $vaultShortcut = $vaultShell.CreateShortcut($vaultLink)
    $vaultShortcut.TargetPath = $vaultTarget
    $vaultShortcut.WorkingDirectory = $vaultInstallDirectory
    $vaultShortcut.IconLocation = $vaultTarget + ',0'
    $vaultShortcut.Description = '保存与恢复单屏、多屏桌面图标布局'
    $vaultShortcut.Save()
} finally {
    if ($vaultShortcut) { [Runtime.InteropServices.Marshal]::ReleaseComObject($vaultShortcut) | Out-Null }
    [Runtime.InteropServices.Marshal]::ReleaseComObject($vaultShell) | Out-Null
}
if (!$NoAutoStart) {
    $vaultEnable = Start-Process -FilePath $vaultTarget -ArgumentList '--enable-autostart' -WindowStyle Hidden -Wait -PassThru
    if ($vaultEnable.ExitCode -ne 0) { throw '开机自启设置未通过核验，请查看软件数据目录的 autostart-error.txt。' }
}
if (!$NoLaunch) { Start-Process -FilePath $vaultTarget -ArgumentList '--startup' -WindowStyle Hidden }
Write-Output ('Installed: ' + $vaultTarget)
Write-Output ('Shortcut: ' + $vaultLink)
if ($NoAutoStart) {
    Write-Output '已按 -NoAutoStart 跳过开机自启设置。'
} else {
    Write-Output '开机自启已启用，登录后在托盘运行。'
}
