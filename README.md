# KTM3u8DL

基于 **.NET 9 + WPF Fluent Design** 的 Windows 多引擎视频与大文件下载器，支持 HLS (`.m3u8`)、DASH (`.mpd`)、HTTP 直链动态多线程与跨重启断点续传（含游戏分卷压缩包、AI 模型等大文件）、主流视频网站解析以及内置网页媒体嗅探。

## 功能特性

- **Fluent 现代界面**：采用 `WPF-UI` 与 Mica 质感，支持浅色 / 深色主题一键切换；任务卡片实时展示下载引擎、活跃并发数、真实速度及重试/失败原因。
- **多引擎自动调度（支持手动指定引擎）**：
  - **HTTP 直链动态多线程 & 大文件下载**：
    - 采用共享区间队列 + 空闲槽位动态领块（1~32 线程）、单文件预分配偏移直写（避免双倍硬盘占用与二次拼接）、块级独立重试与停滞检测。
    - 原生识别常见音视频、压缩包/分卷（`.zip` / `.7z` / `.rar` / `.7z.001` / `.part1.rar` / `.iso`）、安装包及 AI 模型文件（`.safetensors` / `.ckpt` / `.gguf` / `.pt` / `.onnx` / `.bin`），完整保留原始文件名与多段分卷后缀，并自动拦截返回 `200 text/html` 的登录/限流页。
    - **跨重启断点续传**：稳定 `TaskId` 绑定临时文件与原子检查点，支持暂停/继续、单线程 Range 续传，以及签名链接过期后「更新链接并续传」。
    - **磁盘空间预检与写盘错误隔离**：预分配前检查目标盘剩余空间；磁盘满等本地 IO 故障立即暂停并保留断点，不盲目重下。
  - **HLS / DASH 点播与加密流**：支持 `.m3u8` / `.mpd` 解析与常见加密流解密，支持下载前预解析勾选清晰度、音轨与字幕轨道，支持独立点播并发控制与混合字节范围分片。
  - **网站解析（`yt-dlp`）**：支持在设置中按需下载或更新 `yt-dlp.exe`，支持配置并发分片 (`-N`) 与限速 (`--limit-rate`)。
- **全局并发调度与统一限速**：在全局设置中可分别配置直链线程、HLS 点播线程、yt-dlp 分片数、全局总请求上限、单主机并发上限以及全局限速，保存后**即时生效**。
- **内置网页嗅探（WebView2）**：浏览网页时自动拦截媒体流，并支持按严格域名/路径/HTTPS 规则导出 Netscape Cookie，同时服务于直链登录站与 `yt-dlp`（302 跨主机重定向自动隔离凭据）。
- **实用任务管理**：
  - 支持 `名称|链接` 格式批量命名、拖拽入队，以及批量任务「统一归类子目录」（方便游戏分卷/模型组集中存放）。
  - 任务历史采用原子写盘持久化，自动对敏感请求头与签名链接参数脱敏保护，关闭窗口前安全等待检查点落盘。
  - HLS/DASH 任务支持**立即兜底合并**，无需等待重试耗尽即可跳过缺失分片并合并已下载内容。
- **绿色便携模式**：程序目录存在 `portable.flag` 时，配置、日志与下载目录均保存在程序同级文件夹内。

## 快速使用（便携版）

1. 前往本仓库 **Releases** 页面下载最新便携版压缩包并解压到任意可写目录。
2. 确保系统已安装 [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)。
3. 双击运行 `KTM3u8DL.exe` 即可使用。
   - 如需使用网站直解析功能，请先在 **全局设置** 中点击下载 `yt-dlp`。

## 从源码编译与测试

### 环境要求

- Windows 10 / 11
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- WebView2 Runtime（Windows 10/11 通常已预装）

### 编译与回归测试命令

```powershell
# 全量编译（内核 + WPF 客户端 + 回环测试套件）
dotnet build KTM3u8DL.sln -c Release

# 运行核心本地回环回归测试（零外网依赖）
dotnet run --project m3u8-core/KTM3u8DL.Tests/KTM3u8DL.Tests.csproj -c Release
```

### 打包便携版

```powershell
powershell -ExecutionPolicy Bypass -File .\m3u8-wpf\build_package.ps1
```

打包完成后，便携版目录与压缩包将生成在 `_out\` 目录下。

## 目录结构

```text
KTM3u8DL/
├── KTM3u8DL.sln          # 统一解决方案（Core + WPF + Tests）
├── docs/specs/           # 多线程与大文件 P0 接口契约文档
├── m3u8-core/
│   ├── KTM3u8DL/         # 下载内核、全局调度会话与多引擎路由
│   └── KTM3u8DL.Tests/   # 零外网依赖本地回环回归测试套件
└── m3u8-wpf/             # WPF Fluent UI 客户端与便携版打包脚本
```

## 许可说明

本项目采用 [MIT License](LICENSE)，第三方组件（如 `FFmpeg`）许可说明请参阅 `m3u8-wpf/docs/` 目录。
