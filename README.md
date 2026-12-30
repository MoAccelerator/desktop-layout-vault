# 桌面布局保险箱 / DesktopLayoutVault (v1.6.0)

Windows 桌面图标位置保存、恢复、外屏收纳、**异常窗口自动召回**与**窗口防漂移（保留窗口位置与大小）**一体工具。单屏、双屏及其他多屏组合可各自保存多份独立桌面图标布局与窗口位置基线，同时在显示器息屏唤醒、DP 瞬断重连、分辨率/工作区变化或远程桌面切换后，自动修复 `-32000` 隐形死锁、屏外失踪、浏览器扁条塌陷，并将发生整体偏移的窗口精准归位至原位置与原大小。无需管理员权限，支持免安装便携运行或安装到当前用户目录常驻托盘。

基于 **.NET 9 Windows Forms**。v1.6.0 为主窗、对话框和托盘菜单统一使用深色赛博青主题。可拖动标题栏移动窗口，双击可缩放窗口的标题栏切换最大化与还原。最大化遵循所在显示器的任务栏位置，跨屏时按 Per-Monitor V2 重新适配。

双击托盘图标可打开主窗。右键菜单显示已记忆、漂移和异常窗口数，可用 ↑ / ↓ 选择命令、Enter 执行、Esc 关闭。没有可用记录时，“撤回上次窗口归位”会自动禁用。

## 旧版界面参考（v1.6.0 可用文末命令离线预览）

| 桌面图标布局与蓝图预览 | 窗口防漂移与命名预设 | 异常窗口监测与召回 |
| :---: | :---: | :---: |
| ![桌面图标布局](docs/images/main-100.png) | ![窗口防漂移与预设](docs/images/drift-100.png) | ![异常窗口监测](docs/images/rescue-100.png) |

## v1.5.1 稳定性与低功耗架构升级

- **零全局高频事件风暴**：彻底移除系统级 `EVENT_OBJECT_LOCATIONCHANGE (0x800B)` 全局钩子，仅保留 `EVENT_SYSTEM_FOREGROUND` / `EVENT_SYSTEM_MINIMIZEEND` / `EVENT_SYSTEM_MOVESIZEEND` 三个低频系统事件，并辅以每 2 秒仅查询当前前台单句柄 `GetWindowRect` 的极轻吸附 watcher，日常待机与视频播放/滚动期间近乎零 CPU 唤醒。
- **零 250ms 轮询与零重复枚举**：将暂存提交定时器由固定 250ms 轮询改为按最早到期时间精确单次调度；未到期绝不枚举全桌面；窗口激活快速路径与 `ScanAll` 单次枚举共享快照；`NativeDesktop.GetMonitors()` 优先调用 `shcore.dll!GetDpiForMonitor` 消除临时窗口创建开销；顶层枚举按 PID 缓存进程名并硬排除 DWM `Ghost` 与系统 UWP 壳层窗口。
- **跨进程零阻塞与非阻塞异步落盘**：跨进程移动前先执行 `SendMessageTimeoutW(..., 150ms)` 活性探针；`SetWindowPos` 统一附加 `SWP_ASYNCWINDOWPOS` + 非阻塞围栏等待；`SetWindowPlacement` 受限 600ms 异步封装防卡死宿主 UI；`RescueMessageSink.WndProc` 全路径 `PostMessageW` 异步派发零阻塞系统广播；`window-positions.json`、`window-rescue-history.json` 与 `runtime-status.json` 通过每路径单通道 `BackgroundAtomicWriter` 合并异步原子写盘，退出时同步 `Flush` 零丢数据。
- **后台 STA 自动备份、托盘唤醒防白屏与 UI 卡顿诊断**：每 3 分钟自动备份移至单飞后台 STA 线程（带快照缓存，不占 UI `busy` 标志）；托盘隐藏期间零面板列表重建，唤醒时合并请求、自动纠偏离屏坐标、按需惰性刷新当前子标签并防 `ListView` 列宽重入振荡；内置 5 秒 UI 心跳看门狗，UI 线程阻塞超过 4 秒自动将最后执行阶段记录到 `activity.log`。

## 快速开始

从 [GitHub Releases](https://github.com/MoAccelerator/desktop-layout-vault/releases) 下载对应版本的 Windows x64 压缩包，解压后，直接运行 `DesktopLayoutVault.exe` 即可便携使用（已包含完整 .NET 运行时，免安装依赖）。

若需固定路径安装与开机托盘自启，可在解压目录运行 `install.ps1`（将程序安装到 `%LOCALAPPDATA%\Programs\DesktopLayoutVault\DesktopLayoutVault.exe`，与数据目录分离；升级重装时脚本会自动请求正在运行的旧托盘实例平滑退出后再覆盖，并保护桌面上非本程序的同名快捷方式不被误改；也可传 `-NoAutoStart` 或 `-NoLaunch` 按需控制）。

1. 点击 **“保存当前布局”** 并命名（如“单屏工作”或“双屏常用”），每次保存均生成独立记录，同时记录每块显示器的工作区与网格间距。
2. 在左侧列表选择布局，右侧深色蓝图画布会实时展示显示器相对排列、主副屏标识及图标分布点阵。
3. 当屏幕数量、分辨率、排列、主屏与缩放匹配时，点击 **“恢复所选布局”**。恢复前会先执行只读预检（核验自动排列关闭、图标大小一致、网格兼容及新增图标位置冲突），预检通过后自动保存一份“恢复前”撤销备份再移动图标。
4. 需要回退普通恢复时，勾选“显示自动备份和恢复前备份”，选中对应的“恢复前”记录恢复即可。

桌面开启“自动排列图标”或图标大小不一致时，程序会提示先手动调整，绝不擅自篡改系统桌面视图设置。贴近屏幕边缘（偏出边界在单个图标尺寸容差内）的自由摆放图标仍可正常归属与恢复。

## 窗口防漂移与位置/大小记忆

在主窗口顶部切换到 **“窗口守护与防漂移”** 标签页（或在托盘右键点击 **“记录当前窗口位置与大小”** / **“立即归位漂移窗口”** / **“撤回上次窗口归位”**），即可开启按屏幕拓扑自动记忆与恢复窗口位置及大小的保护：

- **双层协同守护（零重复钩子）**：
  - **Layer 1（异常窗口恢复）** 优先处理 `-32000` 隐形死锁、屏外失踪与浏览器扁条塌陷；
  - **Layer 2（窗口防漂移与位置/大小记忆）** 与 Layer 1 共享同一套 `IWindowSystem`、`SetWinEventHook` 与隐藏顶层消息窗，在显示器休眠唤醒、热插拔重连或工作区变化后触发 **1.5s / 4.0s / 7.5s 三阶段防抖巡检**，将偏移超过阈值（默认 `8px`，可配 `4–200px`）的已记忆窗口静默拉回原位置与原尺寸。
- **息屏/睡眠/锁屏防污染状态机**：
  - 监听息屏（`GUID_CONSOLE_DISPLAY_STATE` / `GUID_MONITOR_POWER_ON` 的 `On -> Off` 转换）、休眠挂起（`PBT_APMSUSPEND`）与锁屏/远程断开（`WTS_SESSION_LOCK` / `WTS_CONSOLE_DISCONNECT` / `WTS_REMOTE_DISCONNECT`）；锁屏前若存在当前有效拓扑的暂存调整（如刚完成的 `Win+方向键` 吸附）会先落盘再冻结，息屏/休眠则立即清空暂存并冻结自动基线捕获；
  - 息屏期间系统触发的 `WM_DISPLAYCHANGE` 绝不提前解除冻结；显式唤醒/解锁后额外保持 **10 秒冷却冻结窗口**，彻底防止 Windows 息屏掉屏后把“被系统挤乱的错误坐标”覆盖成基线；若用户在 10 秒冻结期内主动拖拽窗口（`MOVESIZEEND`），会即时固定该窗口跳过后续 4.0s/7.5s 巡检拉回并在解冻后自动提交新基线。
- **冷启动自动基线 + 统一锁定开关**：
  - 启动及窗口激活稳定 5.0 秒后自动将正常可见窗口纳入当前拓扑基线（按真实显示器有效 DPI 区分拓扑，防止 100%↔150% 缩放错用旧像素尺寸），也可随时手动点击“记录当前窗口位置”；
  - 提供统一的 **“锁定基线”** 开关：开启后暂停自动学习日常拖动并在唤醒时按基线还原（手动“记录当前窗口位置”或“更新选中基线”仍可生效）。
- **确定性三阶段 1 对 1 匹配与跨状态无抢焦点恢复**：
  - 按 `Pass 1 (句柄+PID+类名)` → `Pass 2 (唯一 进程+类名+标题)` → `Pass 3 (全量与剩余均唯一的 进程+类名)` 依次 1 对 1 匹配，重启后仍可精准识别，且多开同进程同类名歧义窗口绝不交叉串窗；Layer 1 异常召回优先直达 Layer 2 基线坐标且跳过二次移动。
  - **普通窗口**：后台/自动归位严格使用 `SW_SHOWNOACTIVATE` + `SWP_NOACTIVATE` 防抢焦点；跨 DPI 移动若首次回读偏差 `> 4px` 自动执行最多 1 次补偿 `SetWindowPos`，最终回读仍超标明确报 `VerificationFailed`。
  - **固定尺寸窗口**（无 `WS_THICKFRAME`）：自动附加 `SWP_NOSIZE`，仅恢复坐标并保留原宽高。
  - **最小化窗口**（可选开启）：通过 `SetWindowPlacement` 以 `SW_SHOWMINNOACTIVE (7)` 静默更新 `NormalPosition` 并完整保留 `WPF_RESTORETOMAXIMIZED`，绝不弹出或抢焦点。
  - **最大化窗口**：按 `WindowRect` 准确绑定副屏 Aero Snap 最大化基线（不因跨屏前 `NormalRect` 绑错屏），跨屏最大化先无激活还原再移至目标屏并回读核验；后台唤醒期间若其他应用持有前台焦点，严格保持不抢焦点工作区定位；前台全屏/无边框游戏时最大化切换自动返回 `SkippedGameMode` 跳过。
- **命名布局预设与隔离单步撤回**：
  - 支持随时保存命名预设并标注 **当前拓扑匹配 / 需跨屏适配**（跨拓扑恢复前弹确认框），最多 50 份预设、按拓扑 LRU 保留最近 16 份自动基线，原子持久化至 `window-positions.json`（退出 `Dispose` 时立即刷盘防抖脏数据，损坏自动备份为 `window-positions.corrupt-*.json`）。
  - 手动/预设撤回批与自动巡检撤回批独立隔离，后台巡检绝不覆盖手动撤回；执行撤回时严格核验 `ProcessId` 与 `ClassName` 防句柄复用，同时停止挂起的 4.0s/7.5s 阶段巡检定时器防止反扑重拉。

## 按当前屏幕应用，并收纳外屏图标

当外接显示器未连接或屏幕组合变化时，选中一份多屏预设并点击 **“适配当前屏幕并收纳外屏”**。“双屏历史记录”窗口也提供对应入口。

1. 为当前已连接的屏幕指定对应关系（如将预设主屏映射到当前主屏；刚接回且尚无图标的空副屏在开启“与网格对齐”时，可自动借用同缩放屏幕的工作区网格相位或沿用原间距相位）。
2. 将未连接的屏幕设为“未连接 · 将此屏图标收纳到文件夹”。
3. 核对将摆放的图标数、待移入文件夹的文件清单与无法收纳原因，按需修改收纳文件夹名称（1–80 个字符，自动去除首尾空格）。
4. 点击 **“应用并收纳”**：后台先备份完整原预设、当前布局与文件原路径清单至 `collection-operations\<操作编号>\`，将新建收纳文件夹优先定位到经过工作区边界校验的空闲网格，再按预设摆放已连接屏幕图标，最后另存一份当前屏幕正式布局。

安全与边界保护：
- 仅移动所选预设中明确归属未连接屏幕的个人桌面文件与普通文件夹；快捷方式仅移动 `.lnk` 本身。系统虚拟图标、公共桌面项目、符号链接/重解析点，以及位于桌面下的本软件程序目录或数据目录均自动跳过并保持原样。
- 单项上限 2 GB 或 10,000 个子项，单次收纳总上限 8 GB；窗口打开后异步读取桌面与校验指纹，切换下拉选项时支持 `CancellationToken` 自动取消过期后台预览。
- 开启“与网格对齐”时，基于保存的工作区原点精确换算逻辑列/行（兼容左侧或顶部任务栏及网格间距变化），并按网格步长检测图标碰撞。
- **撤回上次收纳**：点击主窗口 **“撤回上次收纳”** 会先弹出确认窗口，展示最近一次已完成收纳的时间、预设名、收纳文件夹、文件数与受影响图标数；默认仅恢复本次受影响项目的原位置（不覆盖用户后来对其他无关桌面图标的移动，也可勾选恢复全部图标），并在移动文件前先完成目标位置网格预检。
- **中断恢复提示**：若收纳或撤回途中遭遇断电、强制注销或进程被终止，下次启动或刷新时主窗口顶部会显示醒目的琥珀色恢复横幅，支持一键 **“继续回滚”**、打开操作清单或确认忽略。

## 自动备份、默认布局与多屏热插拔守护

- **自动备份**：默认每 3 分钟检查桌面变化并独立保存，保留最近 30 份自动备份；“恢复前”备份保留最近 40 份。手动保存、首次保护、被设为默认的布局以及未完成收纳引用的撤销备份均受保护，不会被自动清理。
- **默认布局**：选中手动布局或首次保护布局后点击 **“设为当前组合默认”**（自动备份与未确认的历史候选不可直接设为默认，需先核对或另存为正式布局）。
- **热插拔自动恢复**：勾选“屏幕切换后恢复默认布局”（默认关闭）后，程序在显示器切换稳定约 8 秒后检查当前屏幕组合；即使显示器在 8 秒防抖窗口内发生 DP 休眠唤醒瞬断重连，也会比对默认布局并在需要时自动恢复；若 Explorer 尚未就绪会自动有限次延迟重试，后台恢复全程使用通知区域气泡提示而不弹出阻塞式模态弹窗。
- **开机自启（托盘）**：手动启用后写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\DesktopLayoutVault`，仅指向固定安装路径 `%LOCALAPPDATA%\Programs\DesktopLayoutVault\DesktopLayoutVault.exe` 并带 `--startup` 参数静默驻留托盘（默认不擅自注册开机自启，完全由用户手动开关决定）。

## 异常窗口恢复（`-32000` 死锁 / 屏外失踪 / 浏览器扁条）

在 **“窗口守护与防漂移”** → **“异常窗口监测”** 子标签页（或通过全局快捷键 / 托盘菜单），即可监控并安全召回因显示器热插拔、DP 休眠唤醒、远程桌面切换导致的异常窗口：

- **三类精准异常检测**：
  1. **`-32000` 隐形死锁**：例如微信（`Weixin.exe`）等窗口在恢复后坐标卡死在 `(-32000, -32000)` 且与所有显示器及工作区无交集。通过 `SetWindowPlacement`（按目标显示器自身任务栏偏移换算，兼容多屏独立左/顶任务栏；后台或游戏态严格使用 `SW_SHOWNOACTIVATE` 防抢焦点）+ `SetWindowPos` 两步拉回并回读核验；对无响应窗口自动跳过并冷却，绝不冻结界面。
  2. **屏外失踪**：凡物理可见面积 `>= 90%` 在活动显示器内的窗口（含窄 Dock 条、悬浮球、任务栏歌词条、上方副屏正常窗及最大化 `-8px` DWM 边）一律保护不误判；仅对完全屏外或屏内残留不足且顶部 48px 标题抓握带越界不可拖回的窗口触发召回。固定尺寸对话框（无 `WS_THICKFRAME`）保持原宽高仅挪位置；`160×28` 最小化槽死锁优先还原 `NormalRect` 尺寸。
  3. **浏览器扁条塌陷**：仅针对 Chrome / Edge / Brave / Vivaldi / Opera 等非置顶（排除 `WS_EX_TOPMOST` 画中画 PiP）、有标题且可调整大小主窗口（`Chrome_WidgetWin_1` + `WS_THICKFRAME`）宽度 `>= 360px` 但高度塌陷到 `24–179px` 的情况，屏内时原地保留位置与宽度并恢复高度；自动触发需曾缓存过正常高度（`>= 360px`），手动扫描随时可选修复。
- **零误伤与游戏静默保护**：
  - 严格排除虚拟桌面/UWP 隐藏（`DWMWA_CLOAKED != 0`）、`ToolWindow`/`NoActivate` 浮窗、附属弹窗（可配置）、壳层/输入法类名及全屏/无边框全屏窗口，对正常窗口硬拒绝移动；后台事件巡检仅保守召回有屏内缓存历史或 `-32000` 主窗，绝不误动刻意停放屏外的特殊窗口。
  - 内置可编辑忽略白名单（默认涵盖常见桌面挂件、桌宠、增强壳层及系统 IME 类名），支持随时添加、移除或恢复默认。
  - **全屏/无边框游戏前台静默保护**：检测到全屏游戏处于前台时，绝不抢占焦点（同时使用 `SW_SHOWNOACTIVATE` 与 `SWP_NOACTIVATE`），不弹窗、不弹气泡通知。
  - **自定义与可移除全局快捷键**：默认快捷键为 `Ctrl+Alt+Shift+R`（带 `MOD_NOREPEAT`），触发时协同执行异常召回与漂移归位；在界面点击快捷键录入框即自动禁用输入法并临时挂起当前热键，支持直接录制或点击 **“移除快捷键”** 完全禁用，快捷键冲突时实时提示。

## 数据目录与迁移

默认数据目录为 `%LOCALAPPDATA%\DesktopLayoutVault`（可通过环境变量 `DESKTOP_LAYOUT_VAULT_HOME` 覆盖，也可点击界面“数据目录”直接打开）：

- `layouts\`：独立原子写入（`WriteThrough`）的桌面图标布局 JSON 快照。
- `collection-operations\`：外屏收纳操作备份、源预设副本与文件移动/回滚状态清单。
- `registry-archives\`：首次运行时后台保存的 Windows 桌面注册表原始缓存与 `.reg` 导出（**请勿双击 `.reg` 导入**；程序绝不写回桌面注册表或重启资源管理器）。
- `recovered-layouts\`：离线提取的 Windows 历史双屏网格候选 JSON 存放目录（可通过顶部 **“双屏历史记录”** 预览、切换或导出候选，确认无误后再生成正式布局或应用并收纳外屏）。
- `settings.json`：自动备份/恢复开关、各屏幕拓扑默认布局映射、异常窗口恢复配置（`windowRescue`）及窗口防漂移配置（`windowPositionGuard`）。
- `window-positions.json`：按屏幕拓扑记忆的窗口位置/大小基线与命名窗口预设，原子写入并在损坏时自动备份。
- `window-rescue-history.json`：异常窗口召回与防漂移归位/撤回统一历史日志（环形保留最近 200 条）。
- `runtime-status.json`：当前运行模式、自启状态与窗口守护/防漂移统计快照。
- `activity.log`：操作与诊断日志（单文件超过 2 MB 自动轮转为 `activity.log.1`）。

## 从源码构建与离线自测

需要 **.NET 9 SDK**（Windows x64）：

```powershell
dotnet build -c Release

# 构建与打包压缩单文件发行包（自动读取 csproj 版本号，不含 PDB 与本地调试路径）
powershell -ExecutionPolicy Bypass -File .\build.ps1

# 安装/升级到当前用户目录（可选 -NoLaunch、-NoAutoStart）
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

以下 PowerShell 示例在单独的临时数据目录中运行自测和预览，保留指定输出目录中的图片和报告。请在 `bin\Release\net9.0-windows` 目录执行。

```powershell
$out = Join-Path $PWD 'previews'
$original = $env:DESKTOP_LAYOUT_VAULT_HOME
$homeDir = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ('dlv-preview-' + [guid]::NewGuid()))
try {
    $env:DESKTOP_LAYOUT_VAULT_HOME = $homeDir.FullName
    dotnet .\DesktopLayoutVault.dll --self-test
    foreach ($page in 'preview','drift-preview','rescue-preview','collection-preview','history-preview','tray-menu-preview','dialog-preview') {
        dotnet .\DesktopLayoutVault.dll "--render-$page" (Join-Path $out "$page.png") --preview-scale 1.5
    }
} finally {
    $env:DESKTOP_LAYOUT_VAULT_HOME = $original
    Remove-Item -LiteralPath $homeDir.FullName -Recurse -Force
}
```

- `--self-test` 包含 179 项原有回归测试和新增的窗体、缩放、菜单、GDI 资源及 PNG 圆角测试。报告默认保存在 `%TEMP%\DesktopLayoutVault-self-test-result.json`，可通过 `DESKTOP_LAYOUT_VAULT_TEST_REPORT` 指定其他路径。
- 所有 `--render-*` 命令默认使用模拟数据。`--preview-scale` 支持 1 至 2.5，默认值为 1。主窗、守护页、托盘与对话框生成同名 `.json` 报告。历史网格和收纳预览保留 `.png.json` 的命名。
- `--render-rescue-preview` 可加 `--rescue-subtab 0`、`1`、`2` 或 `3`，分别对应防漂移、异常监测、历史记录和守护设置。`--render-history-preview` 单独预览双屏历史网格。
- `--render-collection-preview` 可用 `--collection-source <布局 ID>` 读取 `DESKTOP_LAYOUT_VAULT_HOME` 指定目录中的布局，目标桌面仍为模拟数据。

以下命令面向真实桌面和运行实例，请与离线验证分开使用。

- `--diagnose` 会读取当前桌面、保存快照并备份原始缓存。
- `--verify-restore`：严格只读预检当前桌面恢复可行性，不移动桌面图标，也不修改数据目录。
- `--exit-running`：通知正在运行的托盘实例在空闲时平滑退出（供升级脚本调用）。

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
