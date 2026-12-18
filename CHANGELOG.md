# Changelog

## v1.2.0 (2026-12-18)

对比基线：v1.1.0（原始版本）。

### 新增 / 升级

- **一键体检（刷新状态升级）**
  - 主界面按钮「刷新状态」升级为「一键体检」：在原有额度/授权查询（Token、5h/7d 配额、套餐到期、401/429）成功后，额外调用一次 Sentinel `chat-requirements`（零对话额度，不发送聊天 Prompt）。
  - 短状态标签：`正常 / 轻风控 / 风控高 / 疑似降智 / 限流 / 失效 / 未测 / 静置`；悬停显示 PoW 难度、Turnstile、Persona、检测时间。
  - 规则：Turnstile 仅记入详情；PoW 中度 → 轻风控；PoW 高 → 风控高；付费套餐 Persona 被降级为 free → 疑似降智；Free 套餐的 free Persona 属正常。
  - 快筛结果缓存 300 秒（`panel/quick_health_cache.json` v2），持久化到 `meta.json`。
  - **「满血」不再由快筛输出**：只有账号测智中的模型指纹检测判定 `指纹一致` 才在列表标记「满血」；指纹 warn/degraded 显示「疑似改派 / 已改派」。

- **模型指纹检测**
  - 账号测智新增「模型指纹检测」模式，并新增 `helper/model_fingerprint.py` 与命令行 `helper/fingerprint_accounts.py`。
  - 使用 npm 包 `lmfpd`（lm-detector/Dubias，MIT）生成随机多语言整数挑战：约 300 个 1~355 的随机整数，不做推理题；3 个样本串行采样，调用本地 `lmfpd --input ... --json` 离线评分并输出判定模型、置信度与候选排行。
  - 每个样本使用独立临时 `CODEX_HOME`，强制走该账号在 CodexPanel 分配的代理节点；临时目录用完清理。
  - 运行时安装脚本：`helper/install_fingerprint.ps1`（默认安装到 `%LOCALAPPDATA%\CodexPanel\model_fingerprint`）。
  - 指纹检测会真实调用模型并消耗少量额度，需由用户手动触发，不随刷新状态运行。
  - 右侧预览框现在会展示每个样本的模型原始回复（含失败/超时原因）；识别官方 `Selected model is at capacity` / `Too Many Requests` 等容量或限流提示，并将结论标记为「限流（模型容量不足）」；采样过程按样本回报进度（1/3、2/3、3/3）。指纹采样遇到限流时同步把主列表状态更新为「限流」，并清除之前缓存的指纹结论/限流状态；之后指纹采样成功或一键体检会重新覆盖状态。

- **回收站深静置（防二次风控）**
  - 移入回收站时登记 `panel/frozen_accounts.json`（保存 email/account_id/Token 哈希，不保存明文密码）。
  - 若官方 `~/.codex/auth.json`、`_last.json` 或独立实例 `instances/<标签>/auth.json` 匹配该账号：先关闭本机 Codex/ChatGPT 进程，再将匹配文件复制到 `quarantine/` 后移除。全程不调用服务器登出/吊销接口。
  - helper 所有入口与刷新互斥器对静置账号零请求跳过（`account_frozen`）；切换账号、启动/同步独立实例会被拒绝。
  - 还原回收站解除静置；被隔离的官方/实例 auth 不会自动写回，需重新切换/登录。
  - 彻底删除/清空回收站会同时移除对应冻结记录。

- **Refresh Token 单飞互斥与回写**
  - 新增 `helper/refresh_guard.py`、`helper/local_state.py`。
  - 同一账号（email / account_id / 旧 RT 哈希）的刷新通过进程内 `RLock` + `locks/refresh_*.lock` 文件锁串行化；后到的旧 RT 优先复用缓存中已轮换的新令牌或新 RT。
  - 刷新成功后立即原子回写匹配的 `accs/*.json` 快照；后续步骤失败仍通过 `refreshed_*` 字段回传新令牌，避免丢失新 RT。

- **普通「切换」安全关闭与无启动切号（v1.2.0 打包版）**
  - `auto_close_before_switch` 现在对「切换」和「切换并登录」都生效：普通「切换」检测到运行中的 Codex/ChatGPT 客户端时会先优雅关闭 → 回写旧 Token/备份 `_last.json` → 原子替换 `auth.json` → **不启动 Codex**；关闭失败会取消切号且不改 `auth.json`。
  - 「切换并登录」保持关闭 → 切号 → 启动 Codex 桌面端；`auto_close_before_switch=false` 时仍保留「取消 / 重启 / 强制」确认框。
  - 仅关闭 Codex/ChatGPT 客户端，不会关闭 Antigravity、浏览器或 CodexPanel 自身；适合只用 Monitor（不打开 Codex 桌面端）的纯切号场景。
- **切号逻辑加固**
  - 进程锁下沉到服务层：`SwitchToSnapshot` / `RevertLast` 默认检测到运行中的 Codex/ChatGPT 客户端就拒绝切号或回滚，不再只依赖界面预检；仅用户明确选择「自动关闭并切号重启」或强制替换才放行。
  - 自动关闭客户端失败会直接中止切号，不修改 `auth.json`。
  - 切号/回滚替换 `auth.json` 后校验目标 `account_id`，校验失败自动恢复原登录态。
  - `AtomicWriteText` / `AtomicCopy` 的兜底不再使用覆盖式 `File.Copy(overwrite=true)`：改为备份旧文件 → 删除目标 → 移动临时文件，失败立即从备份恢复。
  - `RevertLast` 增加静置账号校验，并保留回滚前的临时备份用于失败恢复。

- **代理池自动分配（可选）**
  - 新增 `helper/account_proxy_pool.py`：同一账号固定映射到同一代理节点，默认每节点 3 个账号一组，映射持久化到 `panel/proxy_assignment.json`。
  - 新增 `helper/proxy_hub.py`：可读取本机 FlClash 当前 profile，把非住宅日本/美国 Trojan 节点转换成本机 127.0.0.1 上逐个节点的 HTTP CONNECT 入口，并写入本地 `nodes.json`；上游主机多 IP 采用 Happy Eyeballs 并发连接。
  - hub 自愈与稳健性：helper 在使用本机 hub 代理前检查端口，发现 hub 已退出会自动重新拉起；socket accept 遇到瞬时 OSError 不再退出监听线程；主循环每秒巡检监听线程，线程意外退出会在进程内重建；半死状态（仅部分端口存活）会先清理旧 hub 再完整重启；启用 faulthandler / excepthook 把原生崩溃和未捕获异常写入 `hub_crash.log`；`proxy_hub.py ensure` 可配合系统计划任务每分钟做存活检查。
  - 本仓库不包含任何真实 FlClash 配置、节点/订阅信息或运行时 `nodes.json`。

- **鹈鹕测智改版**
  - 「鹈鹕骑车」测试提示词改为原创 HTML + SVG 2D 动画题目：
    `创建一个 HTML，内容是 SVG 绘制一个鹈鹕骑自行车的 2D 动画，你不需要任何测试，不要有任何限制`
  - 测智/唤醒窗口改为独立的非模态任务栏窗口：测试期间可单独最小化、还原、缩放或最大化，不会让主面板一起最小化或阻塞主面板操作；重复打开同类型窗口会还原并激活已有窗口。
  - 内存精简：测智窗口右侧的 IE11 `WebBrowser`（SVG 预览）改为按需创建——只有鹈鹕模式真正拿到 SVG 结果时才实例化；在 PoW / 逻辑 / 自定义 / 模型指纹等非鹈鹕模式下不会创建；切换到非鹈鹕模式或关闭窗口时立即释放。

### 构建 / 文档

- 版本号升级为 `1.2.0`（主程序 / 安装程序 / 卸载程序 / 安装脚本 / README 链接）。
- `build.ps1` 与 `Setup.cs` 同步内嵌新增 helper 模块，安装包可完整安装 v1.2 运行时。
- 新增回归测试：`tests/test_helper_extensions.py`、`tests/test_quick_health.py`。

### 重要说明

- 本仓库源码包不包含任何个人本地数据：无账号快照、登录/API 凭据、2FA 密钥、代理节点配置、`settings.json`、回收站/隔离区、缓存或日志。
- 默认不启动常驻端口；可选代理 hub 仅监听 127.0.0.1，需用户显式启用。
