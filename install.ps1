# Codex 账号面板 - 安装脚本（Windows，用户级安装，无需管理员）
#
# 用法：右键“使用 PowerShell 运行”，或在 PowerShell 中执行：
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
#
# 标准安装会做：
#   1. 校验安装包文件 SHA256（存在 SHA256SUMS.txt 时）
#   2. 停止正在运行的旧版本
#   3. 复制到 %LOCALAPPDATA%\Programs\CodexPanel
#   4. 创建桌面快捷方式与开始菜单快捷方式
#   5. 注册“应用和功能”卸载项（当前用户）
#   6. 启动面板（可加 -NoLaunch 不启动）
# 不会修改：Codex 配置、登录态、账号存档、系统 PATH、防火墙。

param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\CodexPanel'),
    [switch]$NoShortcuts,
    [switch]$NoRegistry,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$src = Split-Path -Parent $MyInvocation.MyCommand.Path
$exeSrc = Join-Path $src 'CodexPanel.exe'

if (-not (Test-Path -LiteralPath $exeSrc)) {
    throw "安装包不完整：找不到 $exeSrc"
}

# 1) 校验完整性（有清单时）
$sumFile = Join-Path $src 'SHA256SUMS.txt'
if (Test-Path -LiteralPath $sumFile) {
    foreach ($line in (Get-Content -LiteralPath $sumFile -Encoding ASCII)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $parts = $line.Trim() -split '\s+', 2
        if ($parts.Count -ne 2) { continue }
        $expect = $parts[0].ToLowerInvariant()
        $name = $parts[1].TrimStart('*')
        $file = Join-Path $src $name
        if (-not (Test-Path -LiteralPath $file)) { continue }
        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expect) {
            throw "文件校验失败：$name（可能下载不完整或被篡改）"
        }
    }
    Write-Host '安装包 SHA256 校验通过。' -ForegroundColor Green
}

# 2) 停止旧进程
Get-Process -Name 'CodexPanel' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

# 3) 复制文件
if (-not (Test-Path -LiteralPath $InstallDir)) { New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null }
Copy-Item -LiteralPath $exeSrc -Destination (Join-Path $InstallDir 'CodexPanel.exe') -Force
foreach ($f in @('uninstall.ps1', 'README.md', 'INSTALL.md', 'LICENSE')) {
    $p = Join-Path $src $f
    if (Test-Path -LiteralPath $p) { Copy-Item -LiteralPath $p -Destination (Join-Path $InstallDir $f) -Force }
}
$helperSrc = Join-Path $src 'helper'
if (Test-Path -LiteralPath $helperSrc) {
    $helperDst = Join-Path $InstallDir 'helper'
    if (Test-Path -LiteralPath $helperDst) { Remove-Item -LiteralPath $helperDst -Recurse -Force }
    Copy-Item -LiteralPath $helperSrc -Destination $helperDst -Recurse -Force
}
$targetExe = Join-Path $InstallDir 'CodexPanel.exe'

# 4) 快捷方式
if (-not $NoShortcuts) {
    try {
        $shell = New-Object -ComObject WScript.Shell
        $desktop = [Environment]::GetFolderPath('Desktop')
        $startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
        foreach ($dir in @($desktop, $startMenu)) {
            if (-not (Test-Path -LiteralPath $dir)) { continue }
            $lnkPath = Join-Path $dir 'Codex 账号面板.lnk'
            $lnk = $shell.CreateShortcut($lnkPath)
            $lnk.TargetPath = $targetExe
            $lnk.WorkingDirectory = $InstallDir
            $lnk.IconLocation = ($targetExe + ',0')
            $lnk.Description = 'Codex 账号面板（本地快照 + 账号登录/2FA）'
            $lnk.Save()
        }
        Write-Host '已创建桌面与开始菜单快捷方式。' -ForegroundColor Green
    } catch {
        Write-Host ('快捷方式创建失败（不影响主程序）：' + $_.Exception.Message) -ForegroundColor Yellow
    }
}

# 5) 卸载项（HKCU，无需管理员）
if (-not $NoRegistry) {
    try {
        $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CodexPanel'
        if (-not (Test-Path $key)) { New-Item -Path $key -Force | Out-Null }
        Set-ItemProperty -Path $key -Name 'DisplayName' -Value 'Codex 账号面板'
        Set-ItemProperty -Path $key -Name 'DisplayVersion' -Value '1.0.0'
        Set-ItemProperty -Path $key -Name 'Publisher' -Value 'CodexPanel'
        Set-ItemProperty -Path $key -Name 'InstallLocation' -Value $InstallDir
        Set-ItemProperty -Path $key -Name 'DisplayIcon' -Value ($targetExe + ',0')
        Set-ItemProperty -Path $key -Name 'UninstallString' -Value ('powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $InstallDir 'uninstall.ps1') + '"')
        Set-ItemProperty -Path $key -Name 'InstallDate' -Value (Get-Date -Format 'yyyyMMdd')
        Set-ItemProperty -Path $key -Name 'NoModify' -Value 1 -Type DWord
        Set-ItemProperty -Path $key -Name 'NoRepair' -Value 1 -Type DWord
        $size = 0
        try { $size = [int]((Get-ChildItem -LiteralPath $InstallDir -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1KB) } catch { }
        Set-ItemProperty -Path $key -Name 'EstimatedSize' -Value $size -Type DWord
        Write-Host '已注册卸载项（设置 → 应用 → 已安装的应用）。' -ForegroundColor Green
    } catch {
        Write-Host ('卸载项注册失败（不影响主程序）：' + $_.Exception.Message) -ForegroundColor Yellow
    }
}

Write-Host ''
Write-Host ('安装完成：' + $targetExe) -ForegroundColor Green
Write-Host '面板数据独立存放，不污染官方 .codex 目录：'
$dataDir = if ($env:CODEXPANEL_DATA_DIR) { $env:CODEXPANEL_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'CodexPanel' }
Write-Host ('  ' + $dataDir + '\accs        （账号快照）')
Write-Host ('  ' + $dataDir + '\instances   （独立 CLI 实例）')
Write-Host ('  ' + $dataDir + '\panel       （配置与 2FA 留档）')
Write-Host '安装程序未修改任何 Codex 配置或登录态。'
Write-Host '「账号登录 / 2FA」功能需要本机 Python 3.10+，并安装依赖：python -m pip install curl_cffi pyotp'
Write-Host ''

if (-not $NoLaunch) {
    Start-Process -FilePath $targetExe | Out-Null
}
