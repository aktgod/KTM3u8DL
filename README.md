# KTM3u8DL

基于 **.NET 9 + WPF Fluent Design** 的 Windows 多引擎视频下载器，支持 HLS (`.m3u8`)、DASH (`.mpd`)、HTTP 直链多线程下载、主流视频网站解析以及内置网页媒体嗅探。

## 功能特性

- **Fluent 现代界面**：采用 `WPF-UI` 与 Mica 质感，支持浅色 / 深色主题一键切换。
- **多引擎自动调度**：
  - **HLS / DASH**：支持 `.m3u8` / `.mpd` 解析与常见加密流解密，支持下载前预解析并勾选清晰度、音轨与字幕轨道。
  - **HTTP 直链多线程**：支持 `Range` 分块并发下载与单流回退。
  - **网站解析（`yt-dlp`）**：支持在设置中按需下载或更新 `yt-dlp.exe`，扩展支持 B站、YouTube 等站点视频解析与音视频合并。
- **内置网页嗅探（WebView2）**：浏览网页时自动拦截页面中的 `.m3u8` / `.mpd` / `.mp4` 等媒体流，并附带请求头与 Cookie 一键送入下载队列。
- **实用任务管理**：
  - 支持 `视频名称|链接` 格式批量自定义命名，支持拖拽文件快速入队。
  - 任务历史持久化保存，重启后自动恢复列表。
  - 下载或重试过程中支持**立即兜底合并**，无需等待重试次数耗尽即可跳过缺失分片并合并已下载内容。
- **绿色便携模式**：程序目录存在 `portable.flag` 时，配置、日志与下载目录均保存在程序同级文件夹内。

## 快速使用（二进制版）

1. 前往本仓库 **Releases** 页面下载最新便携版压缩包并解压到任意可写目录。
2. 确保系统已安装 [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)。
3. 双击运行 `KTM3u8DL.exe` 即可使用。
   - 如需使用网站直解析功能，请先在 **全局设置** 中点击下载 `yt-dlp`。

## 从源码编译

### 环境要求

- Windows 10 / 11
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- WebView2 Runtime（Windows 10/11 通常已预装）

### 编译命令

```powershell
dotnet build KTM3u8DL.sln -c Release
```

### 打包便携版

```powershell
powershell -ExecutionPolicy Bypass -File .\m3u8-wpf\build_package.ps1
```

打包完成后，便携版目录与压缩包将生成在 `_out\` 目录下。

## 目录结构

```text
KTM3u8DL/
├── KTM3u8DL.sln          # 解决方案文件
├── m3u8-core/            # 下载内核与多引擎路由（KTM3u8DL.Core）
└── m3u8-wpf/             # WPF Fluent UI 客户端与打包脚本
```

## 许可说明

项目相关许可协议及第三方组件（如 `FFmpeg`）说明请参阅 `m3u8-wpf/docs/` 目录。
