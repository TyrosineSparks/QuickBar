# 更新日志 (Changelog)

## [1.0.2] - 2026-12-28

### 性能优化与内存瘦身
- **移除 WinForms 与 GDI+ 运行时依赖**：使用纯 Win32 `Shell_NotifyIconW`、`CreatePopupMenu` / `TrackPopupMenuEx` 与 `CreateDIBSection` / `CreateIconIndirect` 重写系统托盘服务（支持 `TaskbarCreated` 自动重注册），并改由 `app.manifest` 原生声明 `PerMonitorV2` DPI 感知。
- **按需延迟提取图标与有界缓存**：`CaptureSnapshot()` 不再于枚举窗口时预先调用 `WM_GETICON` 或创建 WIC 位图，仅在实际渲染标题栏、最小化卡片占位或回退栏时按需提取；图标缓存上限 64 项、文件描述缓存上限 128 项，并使用原生 `SHGetFileInfoW` 替代 `System.Drawing.Icon.ExtractAssociatedIcon`。
- **延迟预热（75 ms）**：按下触发键后延迟 `75 ms` 再启动任务栏快照枚举，避免常规短按中键开/关标签页或快速滚轮自动翻页触发无效的 `EnumWindows` 与 UIA COM 分配；快速横滑激活时则立即取消等待并抓拍。
- **隐藏即释放与空闲压缩**：
  - 结束导航（提交、取消或暂停）后立即清空 `_currentSnapshot` 与 `NavigationEngine.Items`，及时释放 UIA COM 引用。
  - `ThumbnailPopupWindow.HidePopup()` 与 `ThumbnailCaptionOverlayWindow.HideOverlay()` 清空视觉树并将窗口缩至 `1 × 1`，释放隐藏期间的大尺寸合成表面；冻结复用 `DropShadowEffect` 实例。
  - 启用 .NET 8 内存节流运行时选项（`System.GC.ConserveMemory=9`、`System.GC.Server=false`、`System.GC.RetainVM=false`），并新增 `MemoryTrimmer` 在启动后、会话结束后及关闭设置窗口后执行空闲 GC 压缩与工作集整理。

### 测试
- 新增原生托盘/Shell 结构体尺寸与 HICON 创建测试、`NavigationEngine.Clear()` 状态释放测试，以及隐藏后重开多窗口卡片的回归校验，自动化测试增至 33 项。

## [1.0.1] - 2026-12-27

### 修复
- 修复任务栏窗口被左侧其他应用“误抢”导致图标间歇性无法循环到的问题。典型场景：当 `Antigravity` 等窗口的标题临时包含 `QQ` 等较短的任务栏按钮名称时，旧版单趟贪心匹配会将其错误吞并到排在左侧的 `QQ` 按钮子窗口列表中，导致原图标暂时从切换队列消失，直到窗口标题变化后才恢复。
- 修复切换到全屏窗口（如浏览器全屏视频、F11 全屏、无边框全屏应用/游戏，尤其在首次使用时）偶发退出全屏的问题：移除对已可见窗口多余的 `ShowWindow(SW_SHOW)` 调用，改为由 `SwitchToThisWindow` 执行原生 Alt+Tab 方式恢复/激活；将 Stage 1 激活等待改为最长 `125 ms` 的快速轮询（避免首次冷启动激活尚未完成就误触发 Stage 2/Stage 3）；并在 Stage 2 中跳过对全屏窗口及置顶窗口的 `HWND_TOPMOST` / `HWND_NOTOPMOST` 切换脉冲，避免破坏全屏层级状态。
- 将 `TaskbarMatcher` 重构为三阶段分层匹配：
  1. **强标识精确匹配**：`AppId`、`ExePath`、资源管理器别名、可执行文件名及非路径 AUMID 词元匹配。
  2. **元数据匹配**：基于 `FileDescription` 与进程名的匹配；已匹配按钮仅允许吸收共享同一应用身份（相同进程名、`AppId` 或安装目录）的子窗口，既阻止跨应用误抢，又保留 `Steam` / `steamwebhelper` 这类启动器多窗口分组。
  3. **严格标题兜底**：仅作用于尚未匹配任何窗口的按钮，仅允许完整标题或分隔符边界匹配（` - `、` — `、` | `），移除宽松的短子串包含判断。

### 优化
- 在 `TaskbarReaderService` 中增加 UIA 瞬时返回 `0` 个任务栏按钮时的单次 `25 ms` 自动重试，并记录 UIA 异常日志。
- 在快照诊断日志中新增 `[MULTI-PROC]` 记录，当同一任务栏分组内出现多个不同进程名时输出提示，便于后续排查。

### 测试
- 新增任务栏防误抢与多阶段匹配回归测试、全屏窗口激活保护策略测试，自动化测试数量由 29 项增至 31 项。

## [1.0.0] - 2026-12-26

### 新增
- 首个正式版本发布。
- 全局零冲突鼠标手势切换：默认鼠标中键水平拖动切换、垂直拖动保留网页/文档自动翻页、短按补发原生中键点击；支持侧键后退/前进（`XButton1` / `XButton2`）与 `Alt + 鼠标中键`。
- 真实 Windows 11 任务栏图标高亮框与正上方统一全尺寸（`260 × 154 DIP`）DWM 实时缩略图，搭配点击穿透底部阴影标题叠层与未选中暗色遮罩。
- 支持一维串联（默认）与二维模式（上下拖动 / 滚轮切换子窗口），修复首次切入多子窗口图标时的首帧展开尺寸问题。
- 全屏及无边框全屏自动禁用、可编辑进程黑名单、异步三阶段窗口激活兜底、深色主题设置界面与托盘诊断日志入口。
