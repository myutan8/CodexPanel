<div align="center">

# CodexPanel

**面向 Windows 的开源 Codex 本地多账号管理、安全切号与协议工具台**

[![Release](https://img.shields.io/badge/release-v1.3.0-10b981?style=flat-square)](https://github.com/myutan8/CodexPanel/releases/latest)
[![Download win-x64](https://img.shields.io/badge/开包即用-下载%20win--x64%20安装包-2563eb?style=flat-square&logo=windows)](https://github.com/myutan8/CodexPanel/releases/download/v1.3.0/CodexPanel-1.3.0-win-x64.zip)
[![License: MIT](https://img.shields.io/badge/license-MIT-3b82f6?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0ea5e9?style=flat-square)](#环境要求)
[![Build](https://img.shields.io/badge/.NET%20Framework-4.8%20(Zero--SDK)-6366f1?style=flat-square)](#方式三从源码零-sdk-构建)
[![Python Helper](https://img.shields.io/badge/Python%20Helper-3.10%2B%20(Optional)-f59e0b?style=flat-square)](#可选配置-python-协议助手环境)

纯原生直连官方 Codex · 默认不开常驻端口 · 不搭本地反代网关 · 不改写 `config.toml` 请求路由（可选本地代理 hub 仅在显式启用时监听 127.0.0.1）

**[⬇️ 开包即用：直接下载 win-x64 成品包](https://github.com/myutan8/CodexPanel/releases/download/v1.3.0/CodexPanel-1.3.0-win-x64.zip)** · [全部版本 (Releases)](https://github.com/myutan8/CodexPanel/releases/latest) · [核心功能](#核心功能) · [技术路线](#技术路线与参考来源) · [安装与部署](#安装与部署) · [快速上手](#快速上手与使用指南)

</div>

---

> ### ✨ v1.3.0 更新（相对 v1.2.0）
>
> - **额度与状态**：本地会话零网络额度同步（10 秒 + 会话文件监听）、顶部额度严格按账号隔离、额度用尽/模型限流分离、重置时间过后按满额展示、状态筛选与剩余额度排序。
> - **测智与画廊**：默认 `gpt-6.3-astra` + `xhigh`；鹈鹕 20 分钟超时；完整 HTML 在隔离 iframe 中显示动图；测智历史仅保留最近 2 批（按批次选择加载）、实时计时、完成后显示 Token/耗时与屏幕居中轻量完成提醒、打开画廊后自动播放与「＋标签」。
> - **保护与体验**：客户端在线锁定当前账号、测试运行中全局禁止切号/回滚、关闭进程不误杀测试子进程；Team 工作区多成员支持；回收站批量勾选；最小化保留任务栏图标；双击不切号；动态标签库与编辑弹窗复制按钮。

> ### ✨ v1.2.0 更新（相对 v1.1.0）
>
> - **一键体检**：主界面「一键体检」（原刷新状态）在查额度/授权的同时，零对话额度附加一次 Sentinel 轻量快筛；短标签 `正常 / 轻风控 / 风控高 / 疑似降智 / 限流 / 失效 / 未测 / 静置`，结果缓存 300 秒。Turnstile 仅记入详情；`满血` 不再由快筛给出。
> - **模型指纹检测**：账号测智新增「模型指纹检测」（`helper/model_fingerprint.py`）。通过 `lmfpd`（npm，MIT）随机整数分布指纹判断实际路由模型，约 300 个 1~355 随机整数、3 样本串行，非智商/推理题，消耗少量额度；只有指纹一致才在列表标记 `满血`。
> - **回收站深静置**：移入回收站即登记冻结身份，隔离匹配的官方/独立实例 `auth.json` 与 `_last.json` 并关闭在途 Codex 客户端；helper 与刷新互斥器全程跳过冻结账号，还原后解除静置。
> - **Refresh Token 单飞互斥**：同账号多线程/多进程刷新加锁并复用已轮换的新 RT，刷新后立即原子回写本地快照；所有异常路径也回传新令牌。
> - **代理池自动分配（可选）**：`helper/account_proxy_pool.py` 按「每节点 3 个账号」稳定分配并持久化；`helper/proxy_hub.py` 可从本机 FlClash 当前配置读取日本/美国非住宅 Trojan 节点并生成本地 HTTP 入口。
> - **鹈鹕测智改版**：原创 HTML + SVG 2D 动画题目。
> - 本仓库不包含任何个人账号快照、登录/2FA 数据、代理节点配置或本机运行数据。

> ### 🔁 切号逻辑（v1.3.0 打包版）
>
> - **切换**（不启动 Codex）：目标账号已是当前账号时只提示；否则先查频控冷却/10 分钟次数限制。若 `auto_close_before_switch` 开启（默认开启）且检测到运行中的 `codex` / `Codex 桌面端` / `ChatGPT(Codex)` 客户端：**先自动优雅关闭**（发 WM_CLOSE，最多等约 3.5 秒，残留进程再结束；关闭失败则取消切号、不修改 `auth.json`）；随后回写旧账号最新 Token、备份 `_last.json`、原子替换 `~/.codex/auth.json`；**切完不启动 Codex**。只影响 Codex/ChatGPT 客户端，不会关闭 Antigravity、浏览器或 CodexPanel 自身。
> - **切换并登录**：执行同样的关闭 → 回写/备份 → 原子切号流程，然后按 `launch_target_mode`（当前为 `desktop`）启动 Codex 桌面端。
> - 如果关闭 `auto_close_before_switch`：检测到运行中客户端时会弹出「取消 / 重启 / 强制」确认框（“强制”不关闭直接切，可能造成旧进程 Token 冲突，不推荐）。
> - 切号受 `switch_cooldown_seconds`（当前 60 秒）与 `max_switches_per_10min`（当前 10 分钟 3 次）保护；提示频控时请等待后再切。
> - 当前账号额度/进程/切号记录保存在 `%LOCALAPPDATA%\CodexPanel\` 本机目录；本仓库与发布包均不包含这些本地数据。
>
> ### 🤝 与 Monitor 1.0 配合（可选，半自动联动）
>
> - Monitor 1.0 会只读 `%LOCALAPPDATA%\CodexPanel\panel\meta.json`、`switch_log.json`、`settings.json` 与 `~/.codex/auth.json` 的 `account_id/email`（不读取 Token、不写 `auth.json`）。
> - Monitor 中 5h 剩余额度 ≤6% 时进入「计划切号」：暂停 Codex 自动重试并在页面提示；你在 CodexPanel 点普通 **「切换」** 即可（本优化版会自动关闭 Codex 再切号，且不启动 Codex）。
> - Monitor 检测到 `auth.json` / `switch_log.json` 变化后，自动用当前账号的 CodexPanel 缓存额度刷新显示、恢复自动重试并提示“已切换账号”。
> - 如果你只想用 Monitor 而不打开 Codex 桌面端：确保 Monitor 没有执行中的 Codex 任务后直接点「切换」即可，无需点「切换并登录」。
>
> ### 🧹 本发布包不包含本地记录
>
> - 源码包与便携包均不包含 `accs/`、`auth.json`、`panel/`、`trash/`、`instances/`、日志、代理节点配置或任何账号/Token/2FA 数据；
> - 运行时由你首次启动 CodexPanel 后在本机生成 `%LOCALAPPDATA%\CodexPanel\` 数据目录；
> - 备份、本机预览图与临时测试产物不会进入发布包。

> ### 🚀 小白两步上手（开包即用 / AI 一键部署）
>
> - **方式 A · 开包即用（推荐）**：直接点击下载 👉 **[CodexPanel-1.3.0-win-x64.zip](https://github.com/myutan8/CodexPanel/releases/download/v1.3.0/CodexPanel-1.3.0-win-x64.zip)**（或访问 [最新 Release 页](https://github.com/myutan8/CodexPanel/releases/latest)）→ 解压后**优先直接双击便携版 `CodexPanel.exe` 运行**（免安装、不写注册表、免管理员；如需自动建桌面/开始菜单快捷方式再运行 `CodexPanel-Setup.exe`）。
> - **方式 B · 交给 AI 一键部署**：如果不想自己折腾下载或 Python 环境，直接复制本仓库链接发给你的 AI 助手（Antigravity / Codex / Cursor / Claude Code 等）：
>   ```text
>   帮我把 https://github.com/myutan8/CodexPanel 这个项目下载并一键安装部署好（顺便帮我配好 curl_cffi 和 pyotp 依赖）
>   ```

## 项目简介

**CodexPanel** 是一款专为 OpenAI Codex（桌面端 MSIX 与官方 CLI `codex.exe`）打造的 Windows 本地多账号管理与切号工具。

针对多账号使用过程中常见的 **Refresh Token 并发刷新碰撞**、**本地中转代理改动配置**、**账号配额与订阅到期不透明** 以及 **2FA / Access Token 维护繁琐** 等痛点，CodexPanel 坚持 **「纯本地原子快照切换 + 按需一次性短进程协议助手」** 的极简架构：

- **原生直连与凭据保护设计**：默认不搭建本地代理网关、不监听常驻端口（可选代理池 hub 仅在显式启用时监听本机回环地址），不修改 Codex 官方直连链路；切号前自动检测运行中的 Codex 进程、优雅退出并回写最新 Refresh Token，保留 `_last.json` 一键回滚点。
- **零重型依赖与极小体积**：主程序使用 Windows 自带 `.NET Framework 4.8` 编译为单个原生 WinForms 可执行文件（`CodexPanel.exe` 约 440 KB，`CodexPanel-Setup.exe` GZip 压缩安装包约 309 KB），无需 Electron、无需 WebView2 运行时、无需管理员权限；实测运行内存仅约 38~45 MB。
- **开箱即用的现代化体验**：提供深色（Dark）/ 浅色（Light）双主题热切换、高 DPI（100%~250%）与小屏自适应、Windows Store Python 假别名自动跳过、隐私脱敏模式、回收站防误删、一键关闭本地 Codex/GPT 进程与多格式导入导出中心。

---

## 目录

- [核心功能](#核心功能)
- [技术路线与参考来源](#技术路线与参考来源)
  - [整体架构](#整体架构)
  - [工程选型理由](#工程选型理由)
  - [设计参考与技术致谢](#设计参考与技术致谢)
  - [源码目录结构](#源码目录结构)
- [安装与部署](#安装与部署)
  - [环境要求](#环境要求)
  - [方式一：便携免安装版（推荐，解压即用）](#方式一便携免安装版推荐解压即用)
  - [方式二：标准安装包（可选）](#方式二标准安装包可选)
  - [方式三：从源码零 SDK 构建](#方式三从源码零-sdk-构建)
  - [可选：配置 Python 协议助手环境](#可选配置-python-协议助手环境)
  - [升级与卸载](#升级与卸载)
- [快速上手与使用指南](#快速上手与使用指南)
  - [1. 账号与额度总览](#1-账号与额度总览)
  - [2. 三合一导入与无痕 OAuth 授权](#2-三合一导入与无痕-oauth-授权)
  - [3. 切换与切换并登录](#3-切换与切换并登录)
  - [4. 账号测智与一键唤醒](#4-账号测智与一键唤醒)
  - [5. 提AT / 改2fa 与离线 TOTP 工作台](#5-提at--改2fa-与离线-totp-工作台)
  - [6. 独立 CLI 多开实例与环境自检](#6-独立-cli-多开实例与环境自检)
  - [快捷键一览](#快捷键一览)
- [导入 / 导出格式兼容矩阵](#导入--导出格式兼容矩阵)
- [网络代理、指纹与并发风控策略](#网络代理指纹与并发风控策略)
- [本地数据位置与权限加固](#本地数据位置与权限加固)
- [安全边界与免责声明](#安全边界与免责声明)
- [常见问题 (FAQ)](#常见问题-faq)
- [开发、测试与贡献](#开发测试与贡献)
- [开源协议与第三方组件](#开源协议与第三方组件)

---

## 核心功能

| 模块 | 功能亮点 |
|---|---|
| **账号与额度总览** | 顶部实时 5 小时 / 每周剩余额度卡片与精准 KPI 统计（拆分可切号 / 仅 AT / 过期授权状态）；列表采用双行高密度排版，支持**左侧勾选框（含表头全选 / 空格勾选）**、**一键「重新授权」**（按邮箱自动匹配本地账号密码 + 最新 2FA 重新协议授权并原地刷新存档）、**剩余额度进度条 + 下方实时倒计时（如 `4h49m` / `4d19h`）**、**会员到期日与「剩 X 天」预警**、**登录凭证到期时间**、**彩色多标签徽章**、**状态右侧小本本快捷打标签**；支持按状态与标签联合筛选及批量标签/导出/移入回收站。 |
| **三合一万能导入 & 无痕 OAuth** | ① **浏览器单个 OAuth 授权**：自动拉起 Chrome 无痕 / Edge InPrivate 完成官方 Codex PKCE 登录并一次性监听回调，防 Cookie 串号；② **账号密码 + 2FA 批量导入（Edge/Chrome 无痕自动填表 · 协议双模式）**：默认逐号启动独立 Edge/Chrome 无痕窗口模拟人工填表完成官方 OAuth 授权（也支持无界面极速协议通道），直出完整可切号 `auth.json` 并附带配额与订阅到期，同时自动同步留底至「提AT/改2fa」列表；③ **万能粘贴 / 文件导入**：自动识别官方 `auth.json`、Cockpit Tools、Sub2API、CPA、Session JSON、Agent Identity、`at-...` 与纯 `refresh_token`。 |
| **双模式安全切号 & 进程管理** | 工具栏、表格右键及系统托盘均区分 **「切换」**（仅原子替换 `auth.json`，不重启客户端）与 **「切换并登录」**（优雅关闭 Codex → 回写旧号最新 RT → 原子切换 → 自动识别 MSIX 桌面端或 CLI 立即启动登录）；左侧底栏新增 **「关闭 Codex/GPT 进程」** 一键清理本地桌面端与 CLI 进程（严格排除浏览器与面板自身）；支持一键回滚到 `_last.json` 与智能推荐安全切号。 |
| **账号测智 & 一键唤醒工作台** | ① **账号测智**：自动同步本机 `%CODEX_HOME%\models_cache.json` 模型目录与对应推理强度挡位（`low` / `medium` / `high` / `xhigh` / `max` / `ultra` / `persistent`），支持 **1~8 并发实测**，内置 **鹈鹕骑车 SVG 测图**（实时矢量预览 + 浏览器多号画廊对比）、**逻辑推理盲测（不变量自动判卷）**、**自定义 Prompt** 与 **零额度 Sentinel PoW 快筛**；② **唤醒账号**：默认自动选用**最低消耗模型（`gpt-5.6-luna` → `gpt-6-luna`）+ `low` 强度发 `"hi"`** 提前开启 5h 倒计时，支持 **1~8 并发唤醒**、自动续期与仅 Token 保活。 |
| **提AT / 改2fa 工作台** | 批量粘贴或 `.txt` 导入（兼容 `----` / `:` / `\|` / Tab、自动区分代理与接码链接）；纯本地离线 **RFC 6238 6 位 TOTP 实时验证码**（点击即复制）；支持 **「执行方式」双模式切换（Edge/Chrome 无痕固定串行 vs 协议高并发）**，统一驱动提取 AT、导入切号存档与换绑 2FA；换绑内置 **三段 180 秒 `pwd_auth_time` 窗口检查**（超时不删旧因子）、**同会话抢救补激活**、**旧因子误清保护（绝不覆盖本地旧密钥）**、**双会话策略（默认全设备登出 / 保留当前会话并导入 AT）** 与右键 **「核验 / 补激活待确认 2FA」** 恢复入口；支持多维筛选、勾选精准批处理、执行期实时队列置顶排序、单号专属代理与代理池轮换；换绑新 2FA 密钥实时落盘至 `twofa_history.log` 并支持随时打开「查看换绑结果」；底部日志区支持上下拖拽调节高度。 |
| **全格式统一导出中心** | 双页签导出中心，覆盖官方 `auth.json` 分文件目录、Cockpit Tools 扁平 JSON 数组、**Sub2API 标准导入包（`sub2api-data` v1）**、**CPA / CLIProxyAPI（分账号 `.json` 目录 / JSON / JSONL）**、Session JSON、Agent Identity、PAT JSON、纯 `refresh_token`、纯 `access_token`、仅已换绑新 2FA 素材行与 Excel UTF-8 BOM `.csv`，支持主面板选中存档交叉匹配密码/2FA 导出。 |
| **独立 CLI 实例多开** | 为每个账号分配独立 `CODEX_HOME`（`instances\<标签>\`），直连官方 `codex.exe`，零共享 Token 避免多开冲突，支持凭据同步状态检测、一键同步与独立启动。 |
| **回收站与环境自检 (Doctor)** | 软删除保护（切号存档与登录/2FA 账号删除均先入 `%LOCALAPPDATA%\CodexPanel\trash\`，可按类型筛选并随时还原）；环境自检提供综合状态评估、进程锁检查、`config.toml` 本地反代 `base_url` 检查与一键恢复、Cockpit 残留清理、存档健康分类（区分可切号 / 仅 AT / 损坏）及 Python 依赖自检。 |
| **双主题、托盘与隐私模式** | 支持 **Dark / Light** 实时热切换、隐私脱敏模式（一键遮罩邮箱/密钥/Token 便于截图录屏）、系统托盘快捷切号与单实例唤醒。 |

---

## 技术路线与参考来源

### 整体架构

CodexPanel 采用 **「C# 本地桌面控制台（零常驻网络） + 按需短进程 Python 协议助手（NDJSON 流式通信）」** 的分层解耦架构：

```mermaid
flowchart LR
    UI["C# WinForms UI (.NET 4.8)<br/>主窗口 / 子窗口 / 托盘 / 双主题"]
    SVC["CodexService 本地核心层<br/>原子切号 · 进程锁 · 配额解析 · 回收站 · 模型目录"]
    FS["本地文件系统隔离存储<br/>.codex/auth.json (官方) · %LOCALAPPDATA%/CodexPanel/ (accs·panel·trash·instances)"]
    OAUTH["OAuthFlow (一次性 PKCE 回调)<br/>无痕浏览器 → localhost:1455"]
    PY["helper/codexpanel_helper.py<br/>一次性短进程 (stdin JSON → stdout NDJSON)"]
    CDP["helper/browser_oauth.py<br/>纯标准库 CDP 驱动 (Edge/Chrome 无痕自动填表)"]
    G2F["helper/gpt2fa/ 协议引擎<br/>TLS 指纹模拟 · Sentinel · 协议登录 · 2FA 换绑"]
    OAI["OpenAI 官方端点<br/>auth.openai.com · chatgpt.com/backend-api"]

    UI --> SVC
    SVC <--> FS
    UI -. 仅用户主动点击 OAuth .-> OAUTH
    OAUTH -. 换取官方 Token .-> OAI
    UI -. 仅主动点击联网功能时启动 .-> PY
    PY --> CDP
    PY --> G2F
    CDP -. 真实 Edge/Chrome 无痕隔离 .-> OAI
    G2F -. 可选代理/系统代理直连 .-> OAI
```

### 工程选型理由

| 维度 | 选型方案 | 设计考量 |
|---|---|---|
| **桌面前端与核心框架** | **C# 5.0 + WinForms（`.NET Framework 4.8`）** | Windows 10/11 系统原生自带运行库与编译器 `csc.exe`，**零外部 SDK 依赖即可从源码构建**；内存占用极低（闲置自动整理工作集），启动速度快，无 Electron 动辄上百 MB 的安装包体积。 |
| **自定义渲染与主题引擎** | **GDI+ 双缓冲自绘控件 + DWM 深浅标题栏** | 通过 [Theme.cs](src/Theme.cs) 与 [Controls.cs](src/Controls.cs) 统一管理颜色语义、抗锯齿圆角卡片、双行配额进度条与高 DPI 缩放（`Per-Monitor-V2`），实现零闪烁的 Dark / Light 实时热切换。 |
| **安全切号机制** | **进程检测 → 旧凭据回写 → `_last.json` 备份 → 原子替换** | 避免 Codex 运行期间直接覆盖 `auth.json` 导致的 Refresh Token 吊销（`refresh_token_reused`）；全程直连官方接口，绝不注入本地中转网关。 |
| **联网协议与 TLS 指纹** | **Python 3.10+ 短进程（`curl_cffi` + `pyotp`）** | 仅在用户主动触发「刷新状态 / 提取 AT / 换绑 2FA / OAuth 协议导入 / 账号测智 / 唤醒账号」时由 C# 拉起一次性子进程，通过 `stdin` 传参、`stdout` 逐行回传 NDJSON 进度与结果，**执行完毕立刻退出，无后台常驻进程**。 |
| **安装包分发** | **自编译 `Setup.exe`（GZip 压缩内嵌载荷）** | [build.ps1](build.ps1) 在编译期使用 `GZipStream` 压缩全部可执行文件、文档与 Python 助手，将单文件安装程序压缩至 ~251 KB，安装全程仅写入用户目录与 `HKCU` 注册表，无需 UAC 管理员权限。 |

### 设计参考与技术致谢

本项目在交互设计、格式生态与底层协议实现上参考或集成了以下开源项目与业界标准：

1. **Cockpit Tools**：参考了其「无痕浏览器 OAuth 授权」「切号后立即重启并登录客户端」的工作流体验，并在导入/导出中心完整兼容 Cockpit Tools 标准扁平 JSON 数组格式（同时兼容旧版嵌套格式导入）。
2. **Sub2API**：参考了其高信息密度的账号总览视觉排版（双行剩余额度进度条、刷新倒计时、会员到期预警与授权状态徽章），并严格对齐 `Wei-Shaw/sub2api` 的 `sub2api-data` v1 导入导出协议（`proxies` / `platform=openai` / `type=oauth` / `chatgpt_account_id` / `client_id` / `expires_at`）。
3. **CPA（CLIProxyAPI）**：严格对齐 `router-for-me/CLIProxyAPI` 的 Codex `auth-dir` JSON 规范（`type=codex` / `id_token` / `access_token` / `refresh_token` / `account_id` / `last_refresh` / `email` / `expired` / `plan_type`），支持按账号分文件目录、JSON 单文件/数组与 JSONL 导出。
4. **[gpt-2fa-porter](helper/gpt2fa/LICENSE)（MIT License）**：`helper/gpt2fa/` 下的浏览器指纹画像、Sentinel 校验、协议登录与在线 TOTP 2FA 换绑核心引擎来源于 `gpt-2fa-porter`（`Copyright (c) 2026 maile456`），完整保留原始 MIT 许可证文件。
5. **[Change-2fa-Password-GPT-Auto](https://github.com/zixfelw/Change-2fa-Password-GPT-Auto)（MIT License）**：`helper/browser_oauth.py` 中的无痕浏览器 UI 改密流程（`auth.openai.com/log-in/password` 直达 + `chatgpt.com/settings/security` 回退 + POST 2xx 响应判定 + 改后重登验证）移植自该项目（`Copyright (c) 2024-2026 Infinity AI Store`）。
6. **Simon Willison — *Pelican Riding a Bicycle* SVG Benchmark**：账号测智模块内置的「鹈鹕骑车 SVG 测图」灵感来源于业界广泛用于直观检验前沿模型绘图与空间推理能力的经典基准提示词，结合本地矢量渲染与浏览器画廊实现多账号横向目视对比。
7. **开放标准与官方客户端规范**：
   - **RFC 6238 / RFC 4226**：离线 6 位 TOTP 验证码纯本地 C# 引擎（[TotpEngine](src/Models.cs)）。
   - **RFC 7636（OAuth 2.0 PKCE）**：官方 Codex 登录授权码 + `code_verifier` 交换流程（[OAuthFlow.cs](src/OAuthFlow.cs)）。
   - **OpenAI Codex CLI / MSIX 原生数据规范**：读取 `%CODEX_HOME%\auth.json`、`config.toml`、`sessions/` 与 `models_cache.json`，保持 100% 原生兼容。

### 源码目录结构

```text
codex-panel/
├─ src/
│  ├─ Program.cs                 # 单实例互斥锁、高 DPI 初始化、全局异常保护与截图自检入口
│  ├─ MainForm.cs                # 侧边栏主窗体、热监听自动刷新、托盘切号与快捷键路由
│  ├─ Theme.cs                   # Dark / Light 双主题色板、DPI 缩放与公用圆角容器/绘制工具
│  ├─ Controls.cs                # 自绘圆角按钮、下拉框、步进器、额度卡片、状态徽章与通知条
│  ├─ Models.cs                  # 数据模型、RFC 6238 离线 TOTP 引擎与隐私脱敏工具
│  ├─ Services.cs                # 核心业务层：原子切号、进程锁、回收站、多格式编解码、模型目录同步
│  ├─ OAuthFlow.cs               # OAuth 2.0 PKCE 一次性本地回调监听与无痕浏览器拉起
│  ├─ Dialogs.cs                 # 账号详情、编辑账号、批量标签、进程锁确认、历史留档查看弹窗
│  ├─ ImportHubDialog.cs         # 三合一导入中心（万能粘贴/文件 + 账号密码2FA + 无痕 OAuth）
│  ├─ ExportDialog.cs            # 全格式统一导出中心（授权文件 + 素材/纯 AT/新 2FA/CSV）
│  ├─ AccountOpsDialog.cs        # 账号测智（SVG/逻辑/自定义/PoW）与唤醒账号并发工作台
│  ├─ IntelGalleryHtml.cs        # 按需生成画廊页面
│  ├─ IntelHistory.cs            # 测智历史保存与按批次读取
│  ├─ ScreenToast.cs             # 整批任务结束时的居中提醒
│  └─ Views/
│     ├─ DashboardView.cs        # 账号与额度主控制台
│     ├─ Login2FaView.cs         # 提AT / 改2fa 工作台（含可拖拽日志分隔栏）
│     ├─ InstancesView.cs        # 独立 CLI 实例多开管理
│     ├─ TrashView.cs            # 回收站工作台
│     ├─ DoctorView.cs           # 环境健康自检工作台
│     └─ SettingsView.cs         # 偏好设置与安全边界
├─ helper/
│  ├─ codexpanel_helper.py       # 一次性短进程协议助手（并发执行、代理池、熔断与 NDJSON 输出）
│  └─ gpt2fa/                    # 协议登录与 2FA 换绑模块（MIT License）
├─ tests/                        # Python 离线测试与 Windows 服务层回归测试
├─ Setup.cs / Uninstall.cs       # 自编译 GZip 安装程序与卸载程序源码
├─ build.ps1                     # 零 SDK 一键编译并打包 dist\ 与 release\ 脚本
├─ install.ps1 / uninstall.ps1   # PowerShell 命令行安装与卸载脚本
├─ INSTALL.md                    # 详细安装、静默部署与故障排查手册
└─ LICENSE                       # MIT 开源许可证
```

---

## 安装与部署

### 环境要求

| 组件 | 要求 | 说明 |
|---|---|---|
| **操作系统** | Windows 10 / 11 (x64) | 无需管理员权限 |
| **.NET Framework** | 4.8 | Windows 10/11 系统自带，无需额外安装 |
| **官方 Codex 客户端** | 桌面应用（MSIX）或 `codex.exe` | 至少安装其一即可无缝切号与登录 |
| **Python（可选）** | Python 3.10+ + `curl_cffi` + `pyotp` | **仅联网功能需要**（刷新状态、提AT、改2FA、账号测智、唤醒）；纯本地切号、离线 TOTP 与回收站无需 Python |

### 方式一：便携免安装版（推荐，解压即用）

1. 从 [Releases](https://github.com/myutan8/CodexPanel/releases) 页面下载 `CodexPanel-1.3.0-win-x64.zip` 与 `SHA256SUMS.txt`，放在同一目录。
2. 在下载目录打开 PowerShell，将压缩包的 SHA-256 与清单中同名文件的哈希值对比。
   ```powershell
   Get-FileHash .\CodexPanel-1.3.0-win-x64.zip -Algorithm SHA256
   Get-Content .\SHA256SUMS.txt
   ```
3. 校验一致后，将 ZIP 完整解压到可写目录，保留 **`CodexPanel.exe`** 与同级 **`helper\`** 目录。双击 **`CodexPanel.exe`** 即可运行，无需管理员权限。解压目录内的 `SHA256SUMS.txt` 用于核对各个文件。

### 方式二：标准安装包（可选）

如果希望自动安装到 `%LOCALAPPDATA%\Programs\CodexPanel` 并创建桌面/开始菜单快捷方式及控制面板卸载项，可在解压目录中双击 **`CodexPanel-Setup.exe`** 按向导安装。

**静默 / 批量脚本部署：**

```powershell
.\CodexPanel-Setup.exe --silent --dir "$env:LOCALAPPDATA\Programs\CodexPanel" --launch
```

可用参数：`--silent`（无界面静默安装）、`--dir <路径>`（自定义目录）、`--no-desktop`（不建快捷方式）、`--launch`（安装后启动）。日志写入 `%LOCALAPPDATA%\CodexPanel-Setup.log`。

> 详细部署与排错步骤也可查阅 [INSTALL.md](INSTALL.md)。

### 方式三：从源码零 SDK 构建

无需安装 Visual Studio 或 .NET SDK，直接使用 Windows 自带 `.NET Framework 4.8 csc.exe` 一键编译全部源码并产出安装包与校验清单：

```powershell
git clone https://github.com/myutan8/CodexPanel.git
cd CodexPanel
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

构建完成后自动生成：
- `dist\CodexPanel-1.3.0-win-x64\`：含 `CodexPanel-Setup.exe`、`CodexPanel.exe`、`Uninstall.exe`、`helper\`、`LICENSE`、`README.md`、`INSTALL.md`、`SHA256SUMS.txt`
- `release\CodexPanel-1.3.0-win-x64.zip`、`release\CodexPanel-1.3.0-source.zip`、`release\SHA256SUMS.txt`

### 可选：配置 Python 协议助手环境

如需启用「刷新状态」「账号测智」「唤醒账号」「提取 AT」「在线换绑 2FA」「账号密码批量导入 OAuth」等联网能力，请在终端安装两个 Python 依赖：

```powershell
python -m pip install -U curl_cffi pyotp
```

> 如本机存在多个 Python 环境，可在面板左侧 **「偏好设置 → Python 路径」** 中手动指定 `python.exe`，或设置环境变量 `CODEXPANEL_PYTHON`、`CODEXPANEL_HELPER`。进入「提AT/改2fa」页面右上角看到绿色 **`● Python 3.x 就绪`** 即配置完成。

### 升级与卸载

- **覆盖升级**：退出 CodexPanel 后直接运行新版 `CodexPanel-Setup.exe`（或替换便携版文件），`%LOCALAPPDATA%\CodexPanel\` 下的存档、实例与 2FA 留档将完整保留（旧版留在 `.codex\` 下的目录也会在首次启动时自动无损迁移）。
- **卸载**：在 Windows「设置 → 应用 → 已安装的应用」中卸载 **Codex 账号面板**，或运行安装目录下的 `Uninstall.exe`（默认询问是否保留 `%LOCALAPPDATA%\CodexPanel` 数据目录，绝不删除官方 `auth.json`）。静默卸载：`Uninstall.exe --silent`（加 `--purge` 将同时清除面板数据目录）。

---

## 快速上手与使用指南

### 1. 账号与额度总览

- **保存当前登录**：先在官方 Codex 客户端登录账号，回到面板点击 **`保存当前`** 输入标签即可生成安全存档。
- **实时配额与到期**：点击 **`刷新状态`** 获取服务端 5h / 7d 剩余额度与刷新倒计时、会员订阅到期日及授权状态（Free / Pro 套餐无 5h 窗口，界面仅展示单条周期进度条，顶部 5h 卡自动标注「该套餐没有 5h 额度」）。
- **标签与批量管理**：点击状态右侧**小本本图标**或勾选多行点击 **`+ 标签`** 快捷分组；通过顶部搜索框 + 状态下拉 + 标签下拉组合筛选，一键批量导出或移入回收站。

### 2. 三合一导入与无痕 OAuth 授权

点击主界面 **`OAuth 授权`** 或 **`+ 导入`** 打开三合一导入中心：
- **粘贴 / 文件导入**：直接粘贴或选择 `.json` / `.txt`，系统自动按结构识别离线秒导或触发联网换取（亦支持直接将文件拖拽到主表格）。
- **账号密码 + 2FA 批量导入**：每行 `邮箱----密码----2FA`（可选第 4 段代理或备注），走官方 Codex PKCE OAuth 生成完整可切号存档并探测配额。
- **OAuth 无痕浏览器授权**：自动打开独立无痕窗口完成官方登录，回调至本地一次性端口 `1455` 自动入库（端口冲突时支持手动粘贴回调 URL）。

> **Free 账号号池机制**：Free 账号可留在号池查看额度与测智，但在切换到 Codex 时会被安全拦截（需 Plus / Pro / Team / Business 套餐）；在「提AT/改2fa」点击「导入切号存档」时，若 Free 账号已有未过期 AT 会直接复用建池，不再重复登录。

### 3. 切换与切换并登录

- **`切换`**：仅原子替换 `auth.json`（先回写旧号最新凭据并备份 `_last.json`），不重启客户端。
- **`切换并登录`**：若检测到 Codex 正在运行，优雅关闭客户端释放 Token 锁 → 原子切号 → 自动启动 Codex 桌面应用（自动识别 MSIX）或 CLI 立即以新账号生效。
- **`更多 ▾ → 回滚到上一次切换前`**：随时一键恢复 `_last.json`。

### 4. 账号测智与一键唤醒

- **账号测智（`▷ 账号测智`）**：
  - 勾选目标账号，选择测试模式（`鹈鹕骑车 SVG 测图` / `逻辑推理盲测` / `自定义 Prompt` / `无损 PoW 快筛`）。
  - 自动读取本机 Codex 模型与完整推理强度挡位（`low` ~ `persistent`），可设置 **`并发 (1~8)`** 与间隔。
- 实测完成后右侧展示静态 SVG 封面、推理 Token 与耗时统计；选中账号点 **`▶ 播放动画`** 可按需打开动图窗口，或用 **`历史记录`** 查看最近 2 个批次（仅加载所选批次，不后台预加载）。
- **唤醒账号（`⏻ 唤醒账号`）**：
  - **极简对话唤醒（默认）**：自动选用最低消耗模型（`gpt-5.6-luna` → `gpt-6-luna` → `gpt-6-sol`）以 `low` 强度发送极简 `"hi"`，提前开启 5h 滚动倒计时并回写主面板；支持 **`并发 (1~8)`**。
  - **仅 Token 续期保活**：零对话额度消耗，仅刷新 OAuth Token 并同步最新配额。

### 5. 提AT / 改2fa 与离线 TOTP 工作台

1. 在左侧文本框粘贴账号素材（每行 `邮箱----密码----2FA`，可选第 4 段 `----AT` / `----代理` / `----接码URL`，兼容 `:` / `|` / Tab 及 `otpauth://`）或点击 **`从 .txt 导入`**，点击靛紫色 **`导入`** 按钮入表。
2. 表格实时显示纯本地计算的 **6 位动态 2FA 验证码与倒计时**，单击验证码单元格即可复制。
3. 勾选目标账号（支持表头全选 / 空格勾选），配置全局代理或代理池、指纹与并发数后点击 **`提取 AT`**、**`导入切号存档`** 或 **`换绑 2FA`**。
4. 换绑过程中服务端生成的候选密钥与激活密钥均会实时追加落盘至 `%LOCALAPPDATA%\CodexPanel\panel\twofa_history.log`（点击右上角 **`2FA 变更历史`** 可随时查阅与导出），避免异常中断丢密钥。
5. 底部协议执行日志区支持**上下拖动分隔栏自由调整高度**，并支持一键导出或清空日志。

### 6. 独立 CLI 多开实例与环境自检

- **独立实例**：从任意有效存档一键创建隔离 `CODEX_HOME` 目录（`%LOCALAPPDATA%\CodexPanel\instances\<标签>\`）并启动独立 `codex.exe` 窗口，互不抢占全局 `auth.json`。
- **环境自检**：一键扫描当前登录态、运行进程、是否存在 `config.toml` 本地代理劫持（提供自动备份后安全注释恢复）、Cockpit 残留文件、重复身份存档与 Python 依赖状态，支持复制诊断报告。

### 快捷键一览

| 快捷键 | 作用 |
|---|---|
| `F5` / `Ctrl+R` | 立即刷新本地账号、额度与客户端状态 |
| `Ctrl+F` | 聚焦当前页面搜索框（支持账号总览 / 提AT改2fa / 回收站） |
| `Ctrl+S` | 保存当前官方客户端登录态为存档 |
| `Ctrl+I` | 打开三合一导入中心 |
| `Ctrl+E` | 打开全格式导出中心 |
| `Ctrl+1` ~ `Ctrl+6` | 快速切换 6 大功能页面 |
| `Space` / `Enter` / `F2` / `Delete` | 表格内勾选 / 切号 / 重命名 / 移入回收站 |

---

## 导入 / 导出格式兼容矩阵

| 格式类型 | 支持导入 | 支持导出 | 说明 |
|---|:---:|:---:|---|
| 官方 `auth.json`（单文件 / 文件夹） | ✅ | ✅ | 标准三件套（`id_token` / `access_token` / `refresh_token`），可直接切号 |
| Cockpit Tools 扁平 JSON 数组 | ✅ | ✅ | 完整字段含 `type=codex`、`expired`、`tags`、`account_name`、`account_structure`（同时兼容旧版嵌套 Cockpit 导入） |
| Sub2API 标准导入包（`sub2api-data` v1） | ✅ | ✅ | 严格对齐 `Wei-Shaw/sub2api`：`type=sub2api-data`、`version=1`、`proxies=[]`、`platform=openai`、`type=oauth`、`chatgpt_account_id`、`client_id`、`expires_at`（无 RT 自动附带 `auto_pause_on_expired=true`） |
| CPA / CLIProxyAPI（分文件 `.json` 目录 / JSON / JSONL） | ✅ | ✅ | 严格对齐 `CLIProxyAPI`：`type=codex`、`expired`、`plan_type` 及完整三件套，支持直接导出分账号 `.json` 放入 `auth-dir` |
| Session JSON / Agent Identity / PAT JSON | ✅ | ✅ | 兼容 `accessToken`、`auth_mode=agentIdentity`、`personal_access_token` |
| 纯 `refresh_token`（`rt_...`） | ✅ | ✅ | 导入时自动调用官方 `oauth/token` 换取完整存档 |
| 纯 `access_token`（每行一条，无邮箱前缀） | ✅ | ✅ | 导入为「仅 AT」号池记录；导出提供独立纯 AT 清单 |
| 账号密码 + 2FA 素材行 / 新 2FA / Excel CSV | ✅ | ✅ | 支持纯素材、含 AT、含专属代理、仅已换绑新 2FA 与 UTF-8 BOM CSV |

> 提示：「账号/2FA 素材导出」中的 Cockpit / Sub2API / CPA 格式仅含已提取的 `access_token`（`id_token` / `refresh_token` 为空）；如需迁移完整可切号存档，请使用「导出授权文件」页签。

---

## 网络代理、指纹与并发风控策略

- **代理优先级**：单账号专属代理 / 代理池轮换 > 手动填写的全局代理 > Windows 系统代理（自动读取系统固定代理，兼容 `http` / `https` / `socks5` 及 `HTTPS_PROXY` / `HTTP_PROXY` / `ALL_PROXY` 环境变量）。可在「偏好设置 → 网络代理」关闭系统代理跟随以切回直连；若系统仅配置 PAC 脚本，请手动填写固定代理（如 `127.0.0.1:7890`）。
- **浏览器指纹对齐**：默认 `自动（跟代理）`，根据代理出口 IP 所属国家自动匹配地区语言与时区画像（未识别时跟随本机系统），亦可手动指定 `us / jp / sg / gb / de / tw / hk`。
- **并发、重试与熔断**：支持 `1~8` 并发；提取 AT 遇到瞬态网络/会话异常自动重试 1 次；遇到 `429` / Cloudflare / Turnstile 风控信号不重试并累计计数，达到「风控熔断」阈值立即安全停止剩余任务。建议多号高并发时务必配置代理池并保留随机间隔。

---

## 本地数据位置与权限加固

CodexPanel 将**官方 Codex 目录**与**面板自身数据目录**完全隔离，避免污染 `%USERPROFILE%\.codex\` 或因重置 Codex 误删账号数据（旧版数据会在首次启动时自动无损迁移）：

```text
%USERPROFILE%\.codex\                # 官方 Codex 目录（可通过 CODEX_HOME 重定向，本工具仅读写 auth.json）
├─ auth.json                         # 当前官方 Codex 登录态
├─ config.toml                       # Codex 官方配置（本工具不改写路由）
└─ models_cache.json                 # 官方 Codex CLI 模型缓存（只读同步模型与挡位）

%LOCALAPPDATA%\CodexPanel\           # 面板独立数据目录（可通过 CODEXPANEL_DATA_DIR 重定向）
├─ accs\                             # 账号快照：<标签>.json、_last.json
├─ trash\                            # 回收站暂存（manifest.json + 软删除凭据）
├─ instances\<标签>\                 # 独立 CLI 多开实例目录
└─ panel\                            # settings.json、meta.json、switch_log.json、
                                     # login_accounts.json、twofa_history.log
```

> **安全提醒**：`accs\*.json` 与 `panel\login_accounts.json` 包含**明文凭据（Token / 密码 / 2FA 密钥）**，请勿同步至公有云盘或提交到 Git 仓库。可在「偏好设置」中一键复制或手动执行以下 Windows ACL 权限加固命令，仅允许当前用户访问：
>
> ```powershell
> icacls "$env:LOCALAPPDATA\CodexPanel" /inheritance:r /grant:r "${env:USERNAME}:(OI)(CI)F"
> ```

---

## 安全边界与免责声明

1. **纯本地运行承诺**：快照管理、额度读取、离线 TOTP、回收站、导出与环境自检均 100% 本地执行，零遥测、零统计上报、无后台常驻监听服务。
2. **仅显式操作触发外网请求**：仅当用户明确点击「OAuth 授权」「刷新状态」「账号测智」「唤醒账号」「提取 AT」「换绑 2FA」「检测出口」时，才直连 OpenAI 官方接口或所配置的代理出口。
3. **免责声明**：本项目仅用于个人合法持有账号的本地备份、环境隔离与效率管理。软件内置的进程检测、频控冷却、随机间隔与熔断机制仅用于减少本地冲突与误操作，**不对账号状态或是否触发平台风控作任何保证**。请遵守 OpenAI 服务条款与当地法律法规，因违规滥用、高频并发或凭据保管不当导致的账号受限或数据损失由使用者自行承担。

---

## 常见问题 (FAQ)

<details>
<summary><strong>1. 便携版 <code>CodexPanel.exe</code> 和 <code>CodexPanel-Setup.exe</code> 选哪个？</strong></summary>

**优先推荐解压后直接双击便携版 `CodexPanel.exe`**：免安装、不写注册表、无需管理员权限，升级时直接替换同目录下的 `CodexPanel.exe` 和 `helper\` 文件夹即可，账号数据保存在 `%LOCALAPPDATA%\CodexPanel\` 不会丢失。  
只有当你希望自动创建桌面/开始菜单快捷方式以及在「设置 → 应用」里注册卸载项时，再运行 `CodexPanel-Setup.exe`。注意：**切勿在压缩包预览界面内直接双击运行**，请先完整解压到普通文件夹，且保持 `CodexPanel.exe` 与同级 `helper\` 目录在一起。
</details>

<details>
<summary><strong>2. 双击主程序或安装包时 Windows SmartScreen 提示「已保护你的电脑」？</strong></summary>

由于开源发布版未购买商业代码签名证书，Windows SmartScreen 会对首次下载的二进制给出提示。可点击「更多信息 → 仍要运行」，或直接拉取源码执行 `.\build.ps1` 本地零 SDK 自行编译，并用 `SHA256SUMS.txt` 核验文件完整性。
</details>

<details>
<summary><strong>3. 提示「缺少 Python / 依赖」或明明装了 Python 却检测不到？</strong></summary>

- 纯本地功能（切号、保存/还原快照、离线 6 位 TOTP、回收站、多格式本地导入导出）**不需要 Python**。
- 联网功能（刷新状态、账号测智、一键唤醒、提 AT、改 2FA、改密、无痕自动填表）需要本机 **Python 3.10+** 以及 `curl_cffi`、`pyotp`：
  ```powershell
  python -m pip install curl_cffi pyotp
  ```
- 若 Windows 把 `python` 指向了微软商店空壳（`WindowsApps\python.exe`），CodexPanel 已内置自动跳过逻辑，会在本机注册表与常见目录（`Programs\Python`、`C:\Python*`、Anaconda / Miniconda）中自动探测真实解释器；若安装在自定义路径，也可在「偏好设置 → 自定义 Python 路径」手动指定 `python.exe`。
</details>

<details>
<summary><strong>4. Windows 中文用户名下刷新状态 / 联网报 <code>curl: (77) error adding trust anchors</code>？</strong></summary>

这是因为 `curl_cffi` 底层 `libcurl` 在 Windows 下无法直接读取含中文用户名路径的 `certifi\cacert.pem`。新版 `helper\codexpanel_helper.py` 已在启动时自动检测中文路径，优先转为 8.3 短路径或原子复制到 `C:\Users\Public\CodexPanel\cacert.pem`（纯 ASCII 目录）并自动注入证书环境变量，更新到最新版即可彻底解决。
</details>

<details>
<summary><strong>5. 提取 AT / 刷新状态提示 <code>SSLError: Connection closed abruptly (curl 35)</code> 或连接超时？</strong></summary>

说明本机直连 `chatgpt.com` / `auth.openai.com` 被重置或超时。请在代理客户端（Clash / FlClash / v2rayN 等）开启「系统代理」，并在面板「偏好设置」确认已勾选 **「默认跟随 Windows 系统代理」**；也可以直接在代理输入框手动填写 `127.0.0.1:7890` 或 `socks5://127.0.0.1:7891`，点击 **「检测出口」** 确认出口 IP 和地区后再执行批量任务。
</details>

<details>
<summary><strong>6. 批量导入多个 JSON 文件或粘贴大段 JSON 时，如何一次全部导入？</strong></summary>

在「导入账号中心 → 粘贴 / 文件导入」支持以下全部批量方式：
- 点击 **「选择 JSON / TXT 文件…」** 按 `Ctrl` / `Shift` 多选多个 `.json` 文件（每个文件独立解析，不会因多行美化 JSON 拼接出错）；
- 点击 **「选择文件夹导入…」** 一键扫描并导入整个目录内的 `.json` / `.jsonl` / `.txt`；
- 直接在文本框粘贴 Sub2API `{"accounts":[...]}`、嵌套 `{"data":{"accounts":[...]}}`、Cockpit 数组 `[...]`、JSONL 或连续拼接的多个 `{...}` 对象（文本框已解除 32KB 长度上限）。
</details>

<details>
<summary><strong>7. 什么是「仅 AT」账号？为什么不能切号、导出「账号----密码----2FA」时也导不出来？</strong></summary>

- 官方 Codex 客户端切换登录态需要完整的 **三件套（`id_token` + `access_token` + `refresh_token`）**；仅通过网页提取或粘贴纯 `accessToken` / `at-...` 导入的账号只包含短期 `AT`，面板会标记为 **「仅 AT」**，可用于号池查看、配额查询和导出给第三方工具（如 Sub2API / CPA），但无法直接作为 Codex 客户端登录态切换。
- 主面板的「账号与额度」只保存 Token 存档，不存储登录密码；只有在「提AT/改2fa」或「导入账号中心 → 账号密码 + 2FA 导入」录入过邮箱密码和 2FA 后，导出中心才会按邮箱交叉匹配并导出 `邮箱----密码----2FA`（没有密码记录的纯令牌存档会在导出时自动标注并默认不勾选）。
</details>

<details>
<summary><strong>8. 「Edge/Chrome 无痕模拟人工」和「协议通道」怎么选？遇邮箱/人机验证怎么办？</strong></summary>

- **Edge / Chrome 无痕（模拟人工 · 更稳）**：固定串行（并发 1），逐号拉起独立隔离的无痕浏览器自动填表并走真实浏览轨迹，适合提取 AT、OAuth 批量导入与换绑 2FA；遇到 Cloudflare 人机验证或手机验证时会**自动暂停**，你在弹出的浏览器窗口手动点过后程序会自动继续。
- **协议通道（无界面 · 高并发）**：支持 1~64 自定义并发与代理池轮换，适合大批量提 AT / 换绑；若遇到官方强制邮箱验证码或手机号绑定，协议通道无法代收验证码，建议改用「浏览器单个 OAuth 授权」或在无痕模式手动过验。
</details>

<details>
<summary><strong>9. 2FA 换绑中途断网、超时或报错，原来的 2FA 会丢吗？去哪里找新密钥？</strong></summary>

- **超时不删旧因子**：每次破坏性操作（禁用旧因子前、注册前、激活前）都会本地校验 180 秒 `pwd_auth_time` 窗口，剩余时间不足直接安全中止，绝不误删旧 2FA。
- **双保险实时留档**：一旦服务端生成候选密钥，程序会第一时间写入列表与 `%LOCALAPPDATA%\CodexPanel\panel\twofa_history.log`（带 `CANDIDATE` / `PENDING_ACTIVATION` / `CONFIRMED` 标记），点击「2FA 变更历史 → 查看换绑结果」可随时找回并导出。
- **失败补救**：若出现「新 2FA 待确认激活」或旧因子已被移除但注册中断，可在该账号行上 **右键 →「核验 / 补激活待确认 2FA（失败恢复）」**，程序会先查服务端 `mfa_info`，已有活跃因子则直接确认，无活跃因子则自动补绑激活。
</details>

<details>
<summary><strong>10. 为什么「修改密码」会提示 <code>verification_required</code> 或 24 小时冷却期？改密后需要做什么？</strong></summary>

- **24 小时冷却期（`sensitive_action_cooldown`）**：OpenAI 在刚换绑过 2FA 或做过敏感安全变更的 24 小时内会暂时禁止改密，属于官方风控策略。**如果既要改密又要换绑 2FA，务必先改密码、再换绑 2FA**。
- **触发邮箱二次验证（`verification_required`）**：部分新环境/异地 IP 账号在通过「当前密码 + 2FA」重验后，OpenAI 仍会强制要求输入邮箱收件箱验证码；改密模式为防卡死会直接安全跳过并保留原密码。
- **改密后重授权**：密码确认修改并重登验证通过后，本地列表密码会自动更新（2FA 不变），且与该邮箱关联的切号存档会自动标为「需要重新授权」，回到「账号与额度」点一次 **「重新授权」** 即可刷新新 Token。
</details>

<details>
<summary><strong>11. 切号前为什么要关闭 Codex 客户端？切号会不会丢对话记录？</strong></summary>

- 如果在 Codex 客户端运行中直接替换 `%USERPROFILE%\.codex\auth.json`，旧进程内存中缓存的旧 Refresh Token 可能会在退出或后台续期时覆盖掉新账号的凭证，甚至触发 RT 碰撞失效。面板在「切换并登录」时会自动优雅退出客户端并回写旧号最新 RT，左侧底栏也提供 **「■ 关闭 Codex/GPT 进程」**（只关本地软件，绝不关浏览器）。
- 切号只替换登录凭据文件 `auth.json`，**不会删除**你的本地项目代码或会话历史目录；如需同时运行多个账号的 CLI，推荐使用左侧 **「独立实例」** 为每个账号分配独立 `CODEX_HOME`。
</details>

<details>
<summary><strong>12. 为什么部分账号只显示一条额度进度条，且顶部 5h 卡片显示「该套餐没有 5h 额度」？</strong></summary>

Free 与 Pro 套餐的官方配额结构不包含 5 小时短窗，面板会自动隐藏 5h 进度条，仅展示实际周期（每周/每月）剩余额度，避免误导显示。
</details>

<details>
<summary><strong>13. 账号数据保存在哪里？怎么备份、迁移或遇到启动异常怎么排查？</strong></summary>

- **面板全部数据目录**：`%LOCALAPPDATA%\CodexPanel\`（包含 `accs\` 切号存档、`instances\` 独立实例、`trash\` 回收站、`panel\` 设置与 2FA 历史），直接复制整个目录即可完整迁移到新电脑。
- **官方当前登录态**：`%USERPROFILE%\.codex\auth.json`（切号前会自动备份上一份到 `_last.json` 供一键回滚）。
- **启动崩溃排查**：若程序异常退出，可查看 `%LOCALAPPDATA%\CodexPanel\crash.log`，携带该日志与系统版本提交 Issue 即可快速定位。
</details>

---

## 开发、测试与贡献

欢迎提交 Issue 与 Pull Request 一起完善 CodexPanel！

```powershell
# 1. 在源码根目录运行离线测试。Windows 下还会调用 .NET Framework 的 csc.exe 编译服务层测试。
python -m unittest discover -s tests -p "test_*.py"

# 2. 零 SDK 编译主程序、卸载程序、压缩安装包与发布包
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

提交 PR 前请确认：
- C# 代码严格兼容 **C# 5.0**（`.NET Framework 4.8 csc.exe` 编译零警告、零错误，勿引入 C# 6+ 语法糖）。
- 不包含任何真实邮箱、密码、Token、2FA 密钥或本机绝对路径。
- 在 Windows 下运行 `python -m unittest discover -s tests -p "test_*.py"`，确认全部通过且未跳过服务层测试。

---

## 开源协议与第三方组件

- 本项目以 **[MIT License](LICENSE)** 开源（`Copyright (c) 2026 CodexPanel contributors`）。
- `helper/gpt2fa/` 下的协议登录与 2FA 换绑模块来源于 **gpt-2fa-porter**（MIT License，完整版权声明见 [helper/gpt2fa/LICENSE](helper/gpt2fa/LICENSE)）。
- `helper/browser_oauth.py` 中的无痕浏览器 UI 改密流程移植自 **Change-2fa-Password-GPT-Auto**（MIT License，`Copyright (c) 2024-2026 Infinity AI Store`）。
  - 改密固定串行 1 并发、由 C# 端密码学随机数生成 20~24 位强密码（成功前仅存内存、绝不写入执行日志），经浏览器 POST 2xx 响应 + 新密码重登验证通过后才更新本地密码并把关联切号存档标记为「需要重新授权」。
  - 常见失败状态码：`verification_required`（触发人机/邮箱/手机验证，直接跳过不暂停）、`sensitive_action_cooldown`（24 小时安全冷却期）、`password_unchanged`（旧密码仍有效，保留原密码）、`password_state_unknown`（新旧密码均无法确认，立即停止整个批量并保留原密码待人工核实）。
- 可选的联网协议能力依赖本机安装的 `Python 3.10+`、`curl_cffi` 与 `pyotp`，这些第三方库不随本仓库分发，请遵循各自开源许可协议使用。
