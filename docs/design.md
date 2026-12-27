# QQSnap 设计文档（v1.0）

## 1. 目标与边界
打造一款 Windows 原生、毫秒级启动、体验对齐 QQ 自带截图核心高频功能的轻量桌面截图工具。

### 第一版包含（核心刚需）
- **常驻托盘 + 全局热键**：静默驻留系统托盘，默认 `Ctrl+Alt+A` 全局唤起（支持自定义与开机自启），完整适配多显示器与混合 DPI 缩放。
- **智能窗口吸附 + 自由框选**：定格全屏后，鼠标移动实时高亮吸附桌面窗口边界，单击选中或拖拽框选；支持八方向锚点微调、拖拽平移与键盘方向键 1px 微调。
- **像素放大镜**：11×11 最近邻像素网格 + 中心十字准星，实时显示选区宽高、物理坐标及 RGB/HEX 色值（按 `C` 复制色值）。
- **QQ 风格悬浮工具栏与标注**：矩形、椭圆、实心渐变箭头、自由画笔、实时像素马赛克、行内文字标注、撤销/重做（`Ctrl+Z`/`Ctrl+Y`），支持颜色与粗细/字号切换。
- **贴图置顶窗（Pin）**：一键将截图钉在所有窗口最前，支持拖拽移动、滚轮缩放（25%–400%）、`Ctrl+滚轮` 调透明度、右键复制/另存/重置/关闭。
- **极速输出**：一键或双击/`Enter` 复制到剪贴板，一键或 `Ctrl+S` 保存 PNG/JPG/BMP，右键/`Esc` 退回或退出。

### 第一版刻意不含
- 滚动长截图、离线 OCR、录屏/GIF（架构保留独立服务接口，二期按需接入）。

## 2. 技术选型与架构
- **技术栈**：C# / .NET 10 WPF + Windows Forms NotifyIcon + Win32 P/Invoke（零外部 NuGet 依赖，纯离线编译，可单文件发布）。
- **统一坐标契约**：截屏像素与标注均以**虚拟桌面物理像素空间**（`Image Pixel Space`：`0..VirtualBounds.Width`, `0..VirtualBounds.Height`）为唯一真理来源，彻底消除混合 DPI 偏移与导出模糊问题。
- **模块划分（四路并行写域隔离）**：
  1. `Native/` + `GlobalHotkeyService` + `ScreenCaptureService` + `WindowDetectorService`（Win32 捕获与窗口检测）
  2. `AnnotationEngine` + `AnnotationRenderer` + `ImageExportService`（标注状态机、矢量/马赛克渲染与导出）
  3. `UI/CaptureOverlayWindow`（全屏定格遮罩、智能选区、放大镜与悬浮工具栏）
  4. `UI/PinWindow` + `UI/SettingsWindow` + `SettingsService` + `TrayService` + `App`（贴图窗、托盘、配置与主控）
