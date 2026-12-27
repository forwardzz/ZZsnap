# QQSnap

一款对标 QQ 自带截图核心体验的 Windows 原生轻量级截图工具（基于 .NET 10 WPF + Win32 P/Invoke，零外部 NuGet 依赖）。

## 核心功能
- **系统托盘常驻 & 全局热键**：默认 `Ctrl + Alt + A` 秒级唤起（可在设置中自定义热键与开机自启动）。
- **多屏 & 混合 DPI 适配**：Per-Monitor V2 感知，在物理像素空间完成截屏与合成，不模糊、不错位。
- **智能窗口吸附**：悬停自动识别桌面窗口真实边界（DWM 扩展框），单击选中或自由拖拽框选，支持八向锚点缩放与方向键 1px 微调。
- **像素放大镜 & 取色**：11×11 最近邻像素网格 + 十字准星，实时显示选区尺寸、物理坐标与 RGB/HEX 色值，按 `C` 一键复制色值。
- **QQ 风格悬浮工具栏 & 标注**：矩形、椭圆、实心渐变箭头、自由画笔、实时像素马赛克、行内文字标注、撤销/重做（`Ctrl+Z` / `Ctrl+Y`），支持粗细/字号与 6 色色板切换。
- **桌面贴图（Pin）**：按 `T` 或点击贴图按钮将截图钉在所有窗口最前，支持拖拽移动、滚轮缩放（25%–400%）、`Ctrl+滚轮` 调透明度、右键复制/另存/关闭。

## 快速构建与运行
```bash
dotnet build QQSnap/src/QQSnap/QQSnap.csproj -c Release
dotnet run --project QQSnap/src/QQSnap/QQSnap.csproj
```

## 运行自动化测试
```bash
dotnet run --project QQSnap/tests/QQSnap.Tests/QQSnap.Tests.csproj
```

## 打包为单文件 exe
```bash
dotnet publish QQSnap/src/QQSnap/QQSnap.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o QQSnap/dist
```
