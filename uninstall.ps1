# Codex 账号面板 - 卸载脚本
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1 -PurgeData
#
# 默认行为：
#   - 停止 CodexPanel 进程
#   - 删除桌面 / 开始菜单快捷方式
#   - 删除“应用和功能”卸载项
#   - 删除安装目录
#   - 保留面板数据目录（%LOCALAPPDATA%\CodexPanel 下的 accs / trash / instances / panel）
# -PurgeData：同时删除 %LOCALAPPDATA%\CodexPanel（及旧版 .codex\ 下的 accs/trash/instances/panel）。不会删除 auth.json，也不会删除 Codex 本身。

param(
    [switch]$PurgeData,
    [string]$InstallDir = ''
)

$ErrorActionPreference = 'Continue'

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Split-Path -Parent $MyInvocation.MyCommand.Path
}

Get-Process -Name 'CodexPanel' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

$links = @(
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Codex 账号面板.lnk'),
    (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Codex 账号面板.lnk')
)
foreach ($l in $links) {
    if (Test-Path -LiteralPath $l) { Remove-Item -LiteralPath $l -Force -ErrorAction SilentlyContinue }
}

Remove-Item -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CodexPanel' -Recurse -Force -ErrorAction SilentlyContinue

if ($PurgeData) {
    $dataDir = if ($env:CODEXPANEL_DATA_DIR) { $env:CODEXPANEL_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'CodexPanel' }
    if (Test-Path -LiteralPath $dataDir) {
        Remove-Item -LiteralPath $dataDir -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host ('已删除面板数据目录：' + $dataDir)
    }
    $codexHome = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
    foreach ($d in @((Join-Path $codexHome 'accs'), (Join-Path $codexHome 'trash'), (Join-Path $codexHome 'instances'), (Join-Path $codexHome 'panel'))) {
        if (Test-Path -LiteralPath $d) {
            Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host ('已删除旧版数据目录：' + $d)
        }
    }
    Write-Host '已按 -PurgeData 清理账号存档与实例目录（auth.json 未动）。'
} else {
    Write-Host '账号存档与独立实例已保留（默认不删除凭据）。'
    Write-Host '如需一起删除：重新运行 uninstall.ps1 -PurgeData'
}

if (Test-Path -LiteralPath $InstallDir) {
    try {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction Stop
        Write-Host ('已删除安装目录：' + $InstallDir)
    } catch {
        # 脚本所在目录可能正被占用，交给后台命令稍后清理
        try {
            Start-Process -FilePath 'cmd.exe' -ArgumentList ('/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q "' + $InstallDir + '"') -WindowStyle Hidden | Out-Null
        } catch { }
        Write-Host ('安装目录将在后台删除：' + $InstallDir)
    }
}

Write-Host '卸载完成。'
