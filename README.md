# QuickBar

面向 Windows 11 的轻量级鼠标手势任务栏窗口快速切换工具。无需反复按下 `Win + 数字` 或将鼠标移到任务栏，在屏幕任意位置按住触发键并拖动即可按真实任务栏顺序切换窗口，松开即激活目标窗口。

- **作者**：TyrosineSparks
- **当前版本**：v1.0.2（[更新日志](CHANGELOG.md)）
- **运行平台**：Windows 11 (x64)

## 核心功能

- **零冲突触发按键**（基于 `WH_MOUSE_LL` 全局低级鼠标钩子、移动死区与带标记 `SendInput` 短按补发）：
  - **鼠标中键（默认）**：水平拖动触发 QuickBar 切换窗口；垂直拖动保留网页/文档原生中键自动翻页（`PreserveMiddleButtonAutoScroll` 默认开启）；短按补发原生中键点击（如浏览器新标签页打开/关闭）。一旦进入 QuickBar 导航状态，上下移动不再误触页面滚动。
  - **侧键后退 / 前进（`XButton1` / `XButton2`）**：按住拖动切换窗口；短按补发原生前进/后退。
  - **`Alt + 鼠标中键`**：零冲突备用触发方式。
- **真实任务栏定位与全尺寸 DWM 实时缩略图**：
  - 通过 UI Automation 读取 Windows 11 主/副屏任务栏（`Shell_TrayWnd`、`Shell_SecondaryTrayWnd`）的图标顺序与屏幕坐标。
  - 使用点击穿透的高亮框（`HighlightOverlayWindow`）直接框选当前落点的任务栏图标。
  - 在对应任务栏图标正上方显示统一全尺寸（`260 × 154 DIP`）的实时 **DWM 缩略图**（`ThumbnailPopupWindow`），自动限制在显示器工作区内；搭配独立的点击穿透透明标题叠层（`ThumbnailCaptionOverlayWindow`），在缩略图内部底部绘制带阴影的窗口标题，并对多窗口中未选中项施加暗色遮罩。
  - 任务栏自动隐藏或 UIA 坐标不可用时，自动回退至底部居中悬浮栏。
- **多窗口浏览模式**：
  - **一维串联（默认）**：左右拖动依次遍历各任务栏应用及其全部子窗口。
  - **二维模式（可选）**：左右切换应用图标，上下拖动或滚动滚轮切换该应用的子窗口，内置主轴防误触阻尼。
- **安全与体验细节**：
  - 按住期间点击右键或按 `Esc` 即可取消，不切换窗口。
  - 当前焦点窗口不在任务栏时，自动从第一个任务栏图标（开始菜单按钮旁）起步。
  - 全屏及无边框全屏自动禁用（结合 `SHQueryUserNotificationState`、可见边框对比 `rcMonitor`、桌面外壳排除及自动隐藏任务栏下的最大化窗口保护）。
  - 内置可编辑进程黑名单（默认包含 Blender、Godot、FL Studio、Photoshop、Krita、Figma、Maya、Houdini、Cinema 4D、ZBrush 等 12 项）。
  - 异步三阶段窗口激活策略（还原/显示 + `SwitchToThisWindow` + `AttachThreadInput` → 置顶脉冲 → 带标记的任务栏图标点击 / UIA `InvokePattern` 兜底），兼容顽固或特殊窗口激活。
  - 系统托盘右键菜单内置「打开诊断日志」入口，方便排查定位。
  - 以标准用户权限（`asInvoker`）运行，无 UAC 弹窗（按设计不拦截任务管理器等高权限窗口）。

## 操作说明

| 操作 | 效果 |
| --- | --- |
| 按住触发键并左右拖动 | 超过死区后启动 QuickBar，按任务栏顺序切换窗口 |
| 松开触发键 | 激活当前选中的目标窗口 |
| 短按触发键 | 补发原始按键功能（中键点击 / 侧键前进后退） |
| 按住中键并上下拖动（未触发切换时） | 保留网页/文档原生自动翻页（默认开启） |
| 上下拖动或滚动滚轮（二维模式下） | 切换当前多窗口应用的子窗口 |
| 按住期间点击右键或按 `Esc` | 取消本次操作，保持原焦点窗口 |
| 双击托盘图标 / 右键「设置...」 | 打开偏好设置窗口 |
| 托盘右键「打开诊断日志」 | 查看 `%AppData%\QuickBar\quickbar.log` |

## 默认配置

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| 触发按键 | 鼠标中键 | 可选 `XButton1`、`XButton2`、`Alt + 鼠标中键` |
| 保留中键上下自动翻页 | 开启 | 仅水平拖动超过死区时触发 QuickBar |
| 多窗口模式 | 一维串联 | 可选二维模式 |
| 二维模式下滚轮切子窗口 | 开启 | 仅在二维模式下生效 |
| 移动死区 | `20 px` | 界面滑块范围 `6–80 px` |
| 横向 / 纵向步长 | `180 px` | 界面滑块范围 `20–300 px` |
| 多显示器范围 | 当前光标所在显示器 | 可选所有显示器合并 |
| 仅当前虚拟桌面 | 开启 | 基于 `IVirtualDesktopManager` 过滤 |
| 全屏 / 无边框全屏禁用 | 开启 | 游戏与全屏观影时自动让位 |
| 首尾循环 | 关闭 | 到达边界时停止 |
| 包含已固定未启动图标 | 关闭 | 默认仅遍历已打开窗口 |
| 开机自动启动 | 开启 | 写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |

配置文件路径：`%AppData%\QuickBar\settings.json`  
诊断日志路径：`%AppData%\QuickBar\quickbar.log`（自动轮转，上限 512 KB）

## 下载与使用

1. 前往 [Releases](https://github.com/TyrosineSparks/QuickBar/releases) 下载最新版 `QuickBar-v1.0.2-win-x64.zip`。
2. 确保系统已安装 [.NET 8.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)。
3. 将压缩包解压到任意本地目录，双击运行 `QuickBar.exe`。
4. 启动后常驻系统托盘，双击托盘图标或右键选择「设置...」即可按习惯调整参数。

## 技术栈与项目结构

- **语言与框架**：C# / .NET 8（`net8.0-windows`）、WPF（无 WinForms 依赖）
- **系统集成**：Win32 API（`WH_MOUSE_LL`、`SendInput`、`Shell_NotifyIconW`、`TrackPopupMenuEx`、`SHGetFileInfoW`、`SwitchToThisWindow`、`AttachThreadInput`、`SetWindowPos`、`SHQueryUserNotificationState`）、DWM（`DwmRegisterThumbnail`、`DwmUpdateThumbnailProperties`）、UI Automation（`System.Windows.Automation`）、虚拟桌面 COM（`IVirtualDesktopManager`）
- **依赖情况**：零第三方 NuGet 依赖，支持完全离线构建与测试

```text
QuickBar/
├── App.xaml / App.xaml.cs          # 单实例入口与生命周期管理
├── app.manifest                    # asInvoker 权限与 Windows 兼容性清单
├── CHANGELOG.md                    # 版本更新日志
├── global.json                     # 固定 .NET 8 SDK 版本策略
├── QuickBar.csproj / QuickBar.sln  # 主项目与解决方案
├── Models/
│   ├── AppSettings.cs              # 设置模型、默认值与规范化
│   ├── TaskbarItem.cs              # 任务栏图标项与窗口分组
│   └── WindowEntry.cs              # 窗口元数据模型
├── Native/
│   ├── NativeMethods.cs            # Win32 / DWM P/Invoke 与结构体定义
│   └── VirtualDesktopInterop.cs    # 虚拟桌面 COM 互操作封装
├── Services/
│   ├── DiagLog.cs                  # 诊断日志（轮转写入）
│   ├── FullscreenDetector.cs       # 全屏与无边框全屏检测
│   ├── MemoryTrimmer.cs            # 空闲 GC 压缩与工作集整理
│   ├── MouseHookService.cs         # 全局鼠标钩子、死区与自动翻页透传
│   ├── NavigationController.cs     # 会话调度与预热控制
│   ├── NavigationEngine.cs         # 一维串联 / 二维导航状态机
│   ├── SettingsService.cs          # JSON 配置持久化与自启动注册表
│   ├── TaskbarMatcher.cs           # 任务栏按钮与运行窗口双向匹配
│   ├── TaskbarReaderService.cs     # UIA 任务栏枚举与窗口过滤
│   ├── TrayIconService.cs          # 纯 Win32 托盘图标、原生菜单与日志入口
│   └── WindowActivatorService.cs   # 异步三阶段窗口激活兜底
├── UI/
│   ├── HighlightOverlayWindow.*    # 点击穿透的任务栏图标高亮框
│   ├── SettingsWindow.*            # 深色主题偏好设置窗口
│   ├── ThumbnailCaptionOverlayWindow.* # 点击穿透的底部阴影标题与遮罩叠层
│   └── ThumbnailPopupWindow.*      # 全尺寸 DWM 实时缩略图悬浮窗
└── QuickBar.Tests/
    ├── Program.cs                  # 33 项自动化单元测试（含 STA WPF 测试）
    └── QuickBar.Tests.csproj
```

## 从源码构建与测试

```powershell
# 构建 Release（零外部 NuGet 依赖）
dotnet build QuickBar.sln -c Release

# 运行自动化测试（33 项）
dotnet run --project QuickBar.Tests\QuickBar.Tests.csproj -c Release

# 运行程序
.\bin\Release\net8.0-windows\QuickBar.exe
```

## 开源协议

本项目基于 MIT License 开源，详情请查看 [LICENSE](LICENSE)。
