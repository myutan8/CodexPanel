# Codex 账号面板 - 安装说明

## 安装包内容

```
CodexPanel.exe         主程序（便携版，推荐解压后直接双击运行，免安装免管理员）
CodexPanel-Setup.exe   安装程序（可选，自动建快捷方式与控制面板卸载项）
Uninstall.exe          卸载程序（安装时会写入安装目录）
README.md              功能与安全说明
INSTALL.md             本文件
LICENSE                MIT 开源许可证
helper\                提AT/改2fa 协议助手（codexpanel_helper.py + browser_oauth.py + gpt2fa\，需本机 Python）
SHA256SUMS.txt         文件 SHA256 清单
```

## 系统要求

- Windows 10 / 11 x64
- .NET Framework 4.8（Windows 10/11 自带，不需要额外安装）
- 官方 Codex 客户端（桌面应用或 CLI），用于登录账号
- 「提AT/改2fa」功能需要本机 Python 3.10+，并安装依赖：`python -m pip install curl_cffi pyotp`
- 普通用户权限即可，**不需要管理员**

## 标准安装流程

### 0. 安装前准备

1. 完全退出 Codex 桌面应用、VS Code 中的 Codex 和所有 Codex CLI 窗口。
2. 建议备份现有登录态与存档：
   - `%USERPROFILE%\.codex\auth.json`
   - `%LOCALAPPDATA%\CodexPanel\`（如果已存在；旧版 `.codex\accs` 会在首次启动时自动无损迁移）
3. 把 zip 包解压到一个普通文件夹（不要在压缩包内直接运行）。

### 1. 校验安装包（推荐）

在解压目录打开 PowerShell：

```powershell
Get-FileHash .\CodexPanel-Setup.exe -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

输出的哈希应与 `SHA256SUMS.txt` 中 `CodexPanel-Setup.exe` 那一行一致。

### 2. 启动方式（优先推荐便携版）

**方式 A · 便携免安装（推荐）**：解压后保持 `CodexPanel.exe` 与同级 `helper\` 目录在一起，**直接双击 `CodexPanel.exe` 即可运行**，不写注册表、无需管理员权限。

**方式 B · 标准安装包（可选）**：如果需要自动安装至 `%LOCALAPPDATA%\Programs\CodexPanel` 并创建桌面/开始菜单快捷方式及控制面板卸载项，双击 **`CodexPanel-Setup.exe`** 按向导安装即可：

1. 确认安装目录（默认 `%LOCALAPPDATA%\Programs\CodexPanel`，可修改）。
2. 选择是否创建桌面/开始菜单快捷方式、安装后是否启动。
3. 点击「安装」。

安装程序会自动完成：

1. 停止正在运行的旧版 CodexPanel
2. 写入 `CodexPanel.exe`、`Uninstall.exe`、说明文档和 `helper\` 助手目录
3. 创建桌面与开始菜单快捷方式（名称「Codex 账号面板」）
4. 在当前用户注册表注册卸载项（设置 → 应用 → 已安装的应用）
5. 按勾选启动面板

安装程序**不会**修改：Codex 配置、登录态、账号存档、系统 PATH、防火墙规则。

### 静默安装（可选，适合脚本/批量部署）

```powershell
.\CodexPanel-Setup.exe --silent --dir "$env:LOCALAPPDATA\Programs\CodexPanel" --launch
```

支持的参数：

| 参数 | 作用 |
|---|---|
| `--silent` | 不显示界面，直接安装 |
| `--dir <路径>` | 指定安装目录 |
| `--no-desktop` | 不创建快捷方式 |
| `--launch` | 安装完成后启动程序 |

静默模式退出码 0 表示成功、1 表示失败；执行结果与异常写入 `%LOCALAPPDATA%\CodexPanel-Setup.log`。

### 3. 首次启动与账号初始化

1. 从桌面或开始菜单打开「Codex 账号面板」。
2. 如果还没登录：打开官方 Codex 客户端，用第一个账号登录。
3. 回到面板点「刷新」，点「保存当前」并输入标签（例如「个人」）。
4. 列表出现该账号行（邮箱、套餐、额度进度条、使用中标记）即成功。

### 4. 添加第二个账号

1. 确认面板里的 Codex 客户端均已退出。
2. 在官方 Codex 客户端退出当前账号，登录第二个账号（或直接点「OAuth 授权」在无痕浏览器中直接新增）。
3. 回到面板点「刷新」，点「保存当前」输入新标签（例如「工作」）。
4. 重复即可添加更多账号。

### 5. 切换与验证

1. 选中目标账号行，点「切换」或「切换并登录」。双击账号行只会打开详情。
2. 当前 `auto_close_before_switch` 默认开启：检测到运行中的 Codex/ChatGPT 客户端时会先优雅关闭（最多约 3.5 秒，残留进程再结束；关闭失败则取消切号、不改 `auth.json`），只关 Codex/ChatGPT 客户端，不关 Antigravity/浏览器/CodexPanel。
3. **「切换」**：关闭（如有需要）→ 回写旧 Token/备份 `_last.json` → 原子替换 `auth.json` → **不启动 Codex**；适合只用 Monitor、不打开 Codex 桌面端的场景。
4. **「切换并登录」**：同样的关闭/切号流程后，再按 `launch_target_mode`（默认 desktop）启动 Codex 桌面端。
5. 若关闭了 `auto_close_before_switch`，运行中的客户端会触发「取消 / 重启 / 强制」弹框；不推荐选“强制”（旧客户端可能持有旧账号 Token）。
6. 点左侧「自检」检查当前登录、客户端进程、config 劫持、cockpit 残留、重复身份、过期 token。

### 6. 升级

运行新版 `CodexPanel-Setup.exe` 即可覆盖程序文件并保留：

- `%LOCALAPPDATA%\CodexPanel\accs\`（账号快照）
- `%LOCALAPPDATA%\CodexPanel\instances\`（独立实例）
- `%LOCALAPPDATA%\CodexPanel\panel\`（面板配置与 2FA 留档）
- `%USERPROFILE%\.codex\auth.json` 与 `config.toml`

升级前请先退出 Codex 账号面板和 Codex 客户端。

### 7. 卸载

**方式 A**：Windows 设置 → 应用 → 已安装的应用 → 找到「Codex 账号面板」→ 卸载。

**方式 B**：运行安装目录里的 `Uninstall.exe`。

卸载时会询问是否同时删除面板数据目录（`%LOCALAPPDATA%\CodexPanel` 下的 `accs` / `trash` / `instances` / `panel`）；默认保留。
删除安装目录、快捷方式和卸载项；**不会删除 `auth.json`，也不会卸载 Codex 客户端**。

静默卸载（保留账号数据）：

```powershell
& "$env:LOCALAPPDATA\Programs\CodexPanel\Uninstall.exe" --silent
```

静默卸载并删除账号存档与独立实例（谨慎使用）：

```powershell
& "$env:LOCALAPPDATA\Programs\CodexPanel\Uninstall.exe" --silent --purge
```

## 常见问题

**Windows 提示「已保护你的电脑」**
因为安装程序与主程序未做商业代码签名。点「更多信息」→「仍要运行」即可。正式分发建议用代码签名证书签名。

**安装程序双击没反应 / 被杀毒软件拦截**
本程序由 .NET Framework `csc.exe` 本地编译，未加壳；若杀毒软件误报，请检查其隔离区并加入信任，或使用源码自行编译。

**切换时提示 Codex 客户端正在运行**
默认 `auto_close_before_switch=true` 时，「切换」/「切换并登录」会自动先关闭 Codex/ChatGPT 客户端再切号（「切换」切完不启动 Codex，「切换并登录」会启动桌面端）。如果已关闭该设置，请先退出 Codex 桌面应用、VS Code 里的 Codex 和所有 CLI，或在弹框中选择取消/重启；「强制」可能造成旧客户端 Token 冲突。

**提示 auth.json 不存在**
先在官方 Codex 客户端登录一个账号；本工具不负责登录流程。

**「提AT/改2fa」提示找不到 Python / 缺少依赖**
安装 Python 3.10+ 并执行 `python -m pip install curl_cffi pyotp`；或设置环境变量 `CODEXPANEL_PYTHON` 指向 `python.exe`。

**提取 AT / 换绑 2FA 提示 `SSLError: Connection closed abruptly (curl 35)`**
说明当前是直连且本机直连 `chatgpt.com` 被重置：请在代理软件（Clash / FlClash / v2rayN 等）里开启「系统代理」，并确认「偏好设置 → 网络代理 → 默认跟随 Windows 系统代理」已勾选；也可以在「提AT/改2fa」页手动填代理（如 `127.0.0.1:7890`），然后用「检测出口」确认能正常返回 IP / 地区。

**Codex OAuth 导入提示要求邮箱验证 / 添加手机号**
说明该账号在 OAuth 授权时被要求额外验证，协议通道无法自动接收邮箱验证码或短信：请先用浏览器手动登录完成验证，或先使用「提取 AT」（不需要 OAuth 授权）。指纹建议保持「自动（跟代理）」或选择与代理出口相同的地区。

**如何提取 AT / 换绑 2FA**
工具栏「提AT/改2fa」→ 粘贴 `邮箱----密码----2FA` → 导入到列表 → 选中后点「提取 AT」或「换绑 2FA」。
换绑结果会弹出新的素材行（请保存）；数据在 `%LOCALAPPDATA%\CodexPanel\panel\login_accounts.json` 与 `%LOCALAPPDATA%\CodexPanel\panel\twofa_history.log`。

**启动独立 CLI 实例提示找不到 codex**
安装官方 Codex CLI，或设置环境变量 `CODEX_EXE` 指向 `codex.exe`。

**便携使用**
不运行安装程序，直接双击 `CodexPanel.exe` 即可；面板数据独立保存在 `%LOCALAPPDATA%\CodexPanel\`，官方目录 `%USERPROFILE%\.codex\` 仅读写 `auth.json`。

## 数据与安全

- 账号快照 `accs\*.json` 是**明文 OAuth 凭据**。请只在本机可信环境保存，不要放进云同步目录。
- 可收紧存档目录权限：

```powershell
icacls "$env:LOCALAPPDATA\CodexPanel" /inheritance:r /grant:r "$env:USERNAME:(OI)(CI)F"
```

- 快照管理不发送网络请求；只有「提AT/改2fa」里由你触发的操作会联网调用 OpenAI。
- 不监听端口、不代理 Codex 流量。
- `panel\login_accounts.json` 保存明文的账号密码、2FA 密钥与 AT，请只在本机可信环境保存。
- 导出文件包含明文凭据，导入后建议删除。

## 开发与发布

在源码目录执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

构建会编译 `CodexPanel.exe`、`Uninstall.exe` 和 `CodexPanel-Setup.exe`（内嵌前两者与 `helper\`），并在 `dist\` 下生成便携目录和对应的 ZIP。
`release\` 下的 `CodexPanel-1.3.0-win-x64.zip`、`CodexPanel-1.3.0-source.zip` 与 `SHA256SUMS.txt` 可用作发布附件。外层清单用于核对两个压缩包，便携包内的清单用于核对解压后的文件。

发布前建议检查：

1. `CodexPanel-Setup.exe` 能在干净用户目录安装并启动
2. 快捷方式 / 卸载项 / 卸载流程正常
3. `SHA256SUMS.txt` 与 zip 内文件一致
4. 有正式证书时对 exe 签名
