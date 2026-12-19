# 安装/更新 CodexPanel 模型指纹检测运行时（lmfpd / Dubias，MIT）
# 用法： powershell -NoProfile -ExecutionPolicy Bypass -File .\install_fingerprint.ps1
$ErrorActionPreference = 'Stop'
$dir = Join-Path $env:LOCALAPPDATA 'CodexPanel\model_fingerprint'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$pkg = Join-Path $dir 'package.json'
if (-not (Test-Path $pkg)) {
    Set-Content -LiteralPath $pkg -Encoding UTF8 -Value '{"name":"codexpanel-fingerprint-runtime","private":true}'
}
Write-Host "安装 lmfpd 到 $dir ..."
npm install --prefix $dir lmfpd@latest --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw "安装失败：npm 退出码 $LASTEXITCODE" }
$js = Join-Path $dir 'node_modules\lmfpd\bin\fpd.js'
if (-not (Test-Path $js)) { throw "安装失败：找不到 $js" }
Write-Host "完成：$js"
Write-Host '还需要本机已安装 Node.js 22+ 与官方 Codex CLI（codex.exe）。'
