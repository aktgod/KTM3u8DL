# KTM3u8DL v2.0.0

基于 **.NET 9 + WPF Fluent Design (`WPF-UI`)** 打造的多引擎视频下载器，支持 HLS (`.m3u8`)、DASH (`.mpd`)、HTTP 直链分块下载、1000+ 视频网站解析（通过 `yt-dlp`）以及内置 WebView2 网页媒体嗅探。

## 主要特性

- **Fluent 现代界面**：基于 `WPF-UI 4.0.2` 与 Mica 质感，支持浅色 / 深色主题一键切换。
- **多引擎自动路由**：
  - **HLS / DASH (`KTM3u8DL.Core`)**：原生支持 `.m3u8` / `.mpd` 解析、加密流解密、清晰度/音轨/字幕轨道预选。
  - **HTTP 直链多线程 (`DirectHttpEngine`)**：支持 `Range` 分块并发下载及单流回退。
  - **网站直解析 (`YtdlpEngine`)**：支持按需下载/更新 `yt-dlp.exe` 到本地 `config/` 目录，支持 B站、YouTube 等 1000+ 站点解析与合并。
- **内置网页媒体嗅探 (`WebView2`)**：自动捕获页面请求中的 `.m3u8` / `.mpd` / `.mp4` 等媒体流及请求头（`Referer` / `User-Agent` / `Cookie`），支持导出 Netscape Cookie 供下载引擎使用。
- **任务管理与兜底合并**：
  - 支持 `视频名称|链接` 批量自定义命名与拖拽入队。
  - 任务历史持久化（`config/tasks_history.json`）。
  - 下载/重试过程中支持**立即兜底合并**，无需等待重试次数耗尽即可跳过缺口合并已下载分片。
- **绿色便携模式**：存在 `portable.flag` 时，配置、日志与下载目录全部保存在程序同级目录。

## 目录结构

```text
KTM3u8DL/
├── KTM3u8DL.sln          # Visual Studio / .NET 解决方案
├── m3u8-core/            # 下载核心库（KTM3u8DL.Core）与多引擎路由
└── m3u8-wpf/             # WPF Fluent UI 桌面客户端与打包脚本
    └── build_package.ps1 # 便携版（green）发布与压缩脚本
```

## 环境要求

- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)（编译源码）
- Windows 10 / 11 + WebView2 Runtime（系统通常已自带）

## 编译与打包

### 编译解决方案

```powershell
dotnet build KTM3u8DL.sln -c Release
```

### 打包便携版（Green）

```powershell
powershell -ExecutionPolicy Bypass -File .\m3u8-wpf\build_package.ps1
```

打包产物将输出至 `_out\KTM3u8DL-2.0.0-green\` 及 `_out\KTM3u8DL-2.0.0-green.zip`（已通过 `.gitignore` 排除，如需分发可上传至 GitHub Releases）。
