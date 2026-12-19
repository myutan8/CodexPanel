# build.ps1 - 构建 CodexPanel 发布包（零 SDK，使用 Windows 自带 .NET Framework 4.8 csc.exe）
# 用法： powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
# 仅校验编译与内嵌资源时设置进程环境变量 CODEXPANEL_BUILD_CHECK_ONLY=1，跳过同步和打包。
#
# 产物：
#   dist\CodexPanel-<Version>-win-x64\
#     CodexPanel-Setup.exe   安装程序（内嵌主程序、卸载程序与 Python 协议助手）
#     CodexPanel.exe         便携主程序
#     Uninstall.exe          卸载程序
#     helper\                Python 协议助手
#     README.md / INSTALL.md
#     SHA256SUMS.txt
#   dist\CodexPanel-<Version>-win-x64.zip

param(
    [string]$Version = '1.3.0'
)

$ErrorActionPreference = 'Stop'
if ($Version.IndexOfAny([System.IO.Path]::GetInvalidFileNameChars()) -ge 0) { throw '版本号不能包含路径或非法文件名字符' }
$checkOnly = $env:CODEXPANEL_BUILD_CHECK_ONLY -eq '1'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist ("CodexPanel-$Version-win-x64")

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) { throw '找不到 .NET Framework csc.exe' }

$fx = Split-Path -Parent $csc
$icon = Join-Path $root 'app.ico'
if (-not (Test-Path -LiteralPath $icon)) { throw '缺少 app.ico' }

$srcDir = Join-Path $root 'src'
$srcFiles = Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File -Recurse | Sort-Object FullName | ForEach-Object { $_.FullName }
if (-not $srcFiles -or $srcFiles.Count -eq 0) { throw '缺少 src\*.cs 源码文件' }

# 安装程序、便携目录和源码使用同一份 helper 清单，不能递归带入本机配置或备份。
$helperInputs = [ordered]@{
    helper_main = 'helper\codexpanel_helper.py'
    helper_browser_oauth = 'helper\browser_oauth.py'
    helper_gpt2fa_init = 'helper\gpt2fa\__init__.py'
    helper_gpt2fa_fingerprint = 'helper\gpt2fa\fingerprint.py'
    helper_gpt2fa_sentinel = 'helper\gpt2fa\sentinel.py'
    helper_gpt2fa_totp = 'helper\gpt2fa\totp.py'
    helper_gpt2fa_protocol_login = 'helper\gpt2fa\protocol_login.py'
    helper_gpt2fa_chatgpt_ops = 'helper\gpt2fa\chatgpt_ops.py'
    helper_gpt2fa_rebind = 'helper\gpt2fa\rebind.py'
    helper_gpt2fa_license = 'helper\gpt2fa\LICENSE'
    helper_local_state = 'helper\local_state.py'
    helper_refresh_guard = 'helper\refresh_guard.py'
    helper_account_proxy_pool = 'helper\account_proxy_pool.py'
    helper_dormant_guard = 'helper\dormant_guard.py'
    helper_model_fingerprint = 'helper\model_fingerprint.py'
    helper_fingerprint_accounts = 'helper\fingerprint_accounts.py'
    helper_quick_health = 'helper\quick_health.py'
    helper_proxy_hub = 'helper\proxy_hub.py'
    helper_install_fingerprint = 'helper\install_fingerprint.ps1'
}
$docs = @('README.md', 'INSTALL.md', 'LICENSE')
$sharedFiles = $docs + @($helperInputs.Values)
foreach ($need in (@('Uninstall.cs', 'Setup.cs') + $sharedFiles)) {
    if (-not (Test-Path -LiteralPath (Join-Path $root $need) -PathType Leaf)) { throw "缺少构建输入：$need" }
}

function Copy-PanelInputs([string]$target, [string[]]$files) {
    foreach ($relative in $files) {
        $dst = Join-Path $target $relative
        [System.IO.Directory]::CreateDirectory((Split-Path -Parent $dst)) | Out-Null
        Copy-Item -LiteralPath (Join-Path $root $relative) -Destination $dst -Force
    }
}

$buildStage = Join-Path ([System.IO.Path]::GetTempPath()) ('codexpanel-stage-' + [System.Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $buildStage | Out-Null

try {
    $appExe = Join-Path $buildStage 'CodexPanel.exe'
    $uninstallExe = Join-Path $buildStage 'Uninstall.exe'
    $setupExe = Join-Path $buildStage 'CodexPanel-Setup.exe'

    Write-Host ('编译 CodexPanel.exe（' + $srcFiles.Count + ' 个源码模块）...')
    & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:"$appExe" /win32icon:"$icon" `
        /r:"$fx\System.Windows.Forms.dll" /r:"$fx\System.Drawing.dll" /r:"$fx\System.Web.Extensions.dll" /r:"$fx\System.Management.dll" `
        @srcFiles
    if ($LASTEXITCODE -ne 0) { throw '编译主程序失败' }

    Write-Host '编译 Uninstall.exe ...'
    & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:"$uninstallExe" /win32icon:"$icon" `
        /r:"$fx\System.Windows.Forms.dll" /r:"$fx\System.Drawing.dll" `
        "$root\Uninstall.cs"
    if ($LASTEXITCODE -ne 0) { throw '编译卸载程序失败' }

    Write-Host '压缩内嵌载荷并编译 CodexPanel-Setup.exe ...'
    $gzDir = Join-Path ([System.IO.Path]::GetTempPath()) ('codexpanel-gz-' + [System.Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $gzDir | Out-Null
    function Compress-Payload([string]$srcFile, [string]$resName) {
        $outFile = Join-Path $gzDir ($resName + '.gz')
        $inStream = [System.IO.File]::OpenRead($srcFile)
        try {
            $outStream = [System.IO.File]::Create($outFile)
            try {
                $gz = New-Object System.IO.Compression.GZipStream($outStream, [System.IO.Compression.CompressionLevel]::Optimal)
                try { $inStream.CopyTo($gz) } finally { $gz.Dispose() }
            } finally { $outStream.Dispose() }
        } finally { $inStream.Dispose() }
        return "/resource:$outFile,$resName"
    }
    try {
        $resArgs = @(
            (Compress-Payload $appExe 'app_payload'),
            (Compress-Payload $uninstallExe 'uninstall_payload'),
            (Compress-Payload (Join-Path $root 'README.md') 'readme_payload'),
            (Compress-Payload (Join-Path $root 'INSTALL.md') 'install_payload'),
            (Compress-Payload (Join-Path $root 'LICENSE') 'license_payload')
            foreach ($entry in $helperInputs.GetEnumerator()) {
                Compress-Payload (Join-Path $root $entry.Value) $entry.Key
            }
        )
        & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:"$setupExe" /win32icon:"$icon" `
            /r:"$fx\System.Windows.Forms.dll" /r:"$fx\System.Drawing.dll" `
            @resArgs `
            "$root\Setup.cs"
        if ($LASTEXITCODE -ne 0) { throw '编译安装程序失败' }
    } finally {
        if (Test-Path -LiteralPath $gzDir) { Remove-Item -LiteralPath $gzDir -Recurse -Force -ErrorAction SilentlyContinue }
    }

    if ($checkOnly) {
        Write-Host '三个程序与内嵌资源编译验证通过，已跳过同步和打包。' -ForegroundColor Green
        return
    }

    # 同步一份便携主程序到项目根目录，方便源码目录直接运行
    try { Copy-Item -LiteralPath $appExe -Destination (Join-Path $root 'CodexPanel.exe') -Force } catch { Write-Host ('提示：根目录 CodexPanel.exe 正在运行，已跳过覆盖（最新产物在 ' + $stage + '）') -ForegroundColor Yellow }

    Copy-PanelInputs $buildStage $sharedFiles

    $lines = @()
    foreach ($f in (Get-ChildItem -LiteralPath $buildStage -File -Recurse | Sort-Object FullName)) {
        if ($f.Name -eq 'SHA256SUMS.txt') { continue }
        $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $rel = $f.FullName.Substring($buildStage.Length + 1).Replace('\', '/')
        $lines += ($hash + '  ' + $rel)
    }
    Set-Content -LiteralPath (Join-Path $buildStage 'SHA256SUMS.txt') -Value $lines -Encoding ASCII

    $zip = Join-Path $dist ("CodexPanel-$Version-win-x64.zip")
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $buildStage '*') -DestinationPath $zip -Force

    # 安全同步到 dist\CodexPanel-<Version>-win-x64（即使其中的 CodexPanel.exe 正在运行也不会误删 helper 等文件）
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $stage 'helper') -Recurse -Directory -Filter '__pycache__' -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem -LiteralPath (Join-Path $stage 'helper') -Recurse -File -Filter '*.pyc' -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
    foreach ($bf in (Get-ChildItem -LiteralPath $buildStage -File -Recurse)) {
        $rel = $bf.FullName.Substring($buildStage.Length + 1)
        $dst = Join-Path $stage $rel
        $dstDir = Split-Path -Parent $dst
        if (-not (Test-Path -LiteralPath $dstDir)) { New-Item -ItemType Directory -Force -Path $dstDir | Out-Null }
        try {
            Copy-Item -LiteralPath $bf.FullName -Destination $dst -Force
        } catch {
            Write-Host ('提示：dist 目录中的 ' + $rel + ' 正在运行，已跳过覆盖（最新产物在 ' + $zip + '）') -ForegroundColor Yellow
        }
    }
} finally {
    Remove-Item -LiteralPath $buildStage -Recurse -Force -ErrorAction SilentlyContinue
}

# 同步生成开源发布产物：release\CodexPanel-<Version>-win-x64.zip / source.zip / SHA256SUMS.txt
$releaseDir = Join-Path $root 'release'
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
$relBinZip = Join-Path $releaseDir ("CodexPanel-$Version-win-x64.zip")
Copy-Item -LiteralPath $zip -Destination $relBinZip -Force

$relSrcZip = Join-Path $releaseDir ("CodexPanel-$Version-source.zip")
if (Test-Path -LiteralPath $relSrcZip) { Remove-Item -LiteralPath $relSrcZip -Force }
$srcTmpRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('codexpanel-src-' + [System.Guid]::NewGuid().ToString('N'))
$srcPkg = Join-Path $srcTmpRoot ("CodexPanel-$Version-source")
try {
    New-Item -ItemType Directory -Path $srcPkg | Out-Null
    Copy-PanelInputs $srcPkg $sharedFiles
    foreach ($rf in @('.gitignore', 'app.ico', 'build.ps1', 'CHANGELOG.md', 'install.ps1', 'setup.cmd', 'Setup.cs', 'Uninstall.cs', 'uninstall.ps1',
                      'tests\test_helper_extensions.py', 'tests\test_quick_health.py',
                      'tests\test_windows_services.py', 'tests\ServiceChecks.cs', 'tests\test_callback.py')) {
        if (Test-Path -LiteralPath (Join-Path $root $rf) -PathType Leaf) { Copy-PanelInputs $srcPkg @($rf) }
    }
    # 只复制本次实际参与编译的源码，不读取父目录的 tests 或本地调试文件。
    foreach ($source in $srcFiles) {
        Copy-PanelInputs $srcPkg @($source.Substring($root.Length + 1))
    }
    Compress-Archive -Path $srcPkg -DestinationPath $relSrcZip -Force
} finally {
    if (Test-Path -LiteralPath $srcTmpRoot) { Remove-Item -LiteralPath $srcTmpRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

$relSums = @()
foreach ($rz in @($relSrcZip, $relBinZip)) {
    $h = (Get-FileHash -LiteralPath $rz -Algorithm SHA256).Hash.ToLowerInvariant()
    $relSums += ($h + '  ' + [System.IO.Path]::GetFileName($rz))
}
Set-Content -LiteralPath (Join-Path $releaseDir 'SHA256SUMS.txt') -Value $relSums -Encoding ASCII

Write-Host ''
Write-Host '构建完成：' -ForegroundColor Green
Write-Host ('  目录: ' + $stage)
Write-Host ('  压缩包: ' + $zip)
Write-Host ('  开源发布: ' + $releaseDir)
Get-ChildItem -LiteralPath $stage -File | ForEach-Object {
    Write-Host ('  {0,-24} {1,8} bytes' -f $_.Name, $_.Length)
}
