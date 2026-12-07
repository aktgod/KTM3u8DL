# KTM3u8DL 大文件下载与稳定性升级接口契约（P0）

- **plan_revision**: `r1`
- **工作区根目录**: `E:\git仓库\KTM3u8DL`
- **目录所有权（严格隔离，禁止越界双写）**:
  - **后端与核心回归测试（Codex / `KTM3u8DL`）**：
    - `m3u8-core/KTM3u8DL/**`
    - `m3u8-core/KTM3u8DL.Tests/**`（新建零外网依赖回归测试项目）
  - **前端、解决方案与本契约（Antigravity）**：
    - `m3u8-wpf/**`
    - `docs/specs/large-file-p0.md`
    - `KTM3u8DL.sln`（待后端测试项目创建后统一纳入）
- **明确排除**：不修改 `HLSLiveDownloader.cs`，不触碰直播录制逻辑。

---

## 1. 公开契约扩展（`KTM3u8Downloader`）

全部新增成员保持向后兼容，不改变现有 `M3u8Core.Download(...)` / `M3u8Core.Probe(...)` 方法签名。

### 1.1 `CoreSettings` 新增可选字段

```csharp
/// <summary>
/// 稳定任务 ID，用于直链临时文件 (.ktdl-&lt;TaskId&gt;.part) 与检查点 (.ktdl-&lt;TaskId&gt;.state.json) 绑定及跨重启续传。
/// 为空时由核心自动生成临时 ID（单次有效）。
/// </summary>
public string TaskId { get; set; } = "";

/// <summary>
/// 直链是否保留远端/原始完整文件名与多段后缀（如 .7z.001、.part1.rar、.safetensors）。默认 true。
/// </summary>
public bool PreserveOriginalFileName { get; set; } = true;

/// <summary>
/// 直链在用户取消或可恢复失败时是否保留 .part 与 .state.json 以便暂停/跨重启续传。默认 true。
/// </summary>
public bool KeepPartialOnCancelOrFailure { get; set; } = true;
```

### 1.2 `CoreResult` 新增字段

```csharp
/// <summary>本次取消或失败后，本地是否保留了可用于续传的检查点与临时文件。</summary>
public bool CanResume { get; set; }

/// <summary>可续传检查点路径（无则为空）。</summary>
public string ResumableStatePath { get; set; } = "";

/// <summary>是否因本地磁盘空间不足或本地磁盘写入 IO 错误中止。</summary>
public bool IsDiskFullError { get; set; }
```

### 1.3 `CoreProgress` 新增字段

```csharp
/// <summary>探测/确定的最终落盘文件名（仅用于前端展示，不改变 TaskId）。</summary>
public string FileName { get; set; } = "";
```

### 1.4 `M3u8Core` 新增静态辅助方法

```csharp
/// <summary>删除指定直链任务在 workDir 中残留的 .part 与 .state.json（供前端"删除/从头重下"调用）。</summary>
public static void CleanupDirectHttpState(string workDir, string taskId);

/// <summary>检查指定直链任务在 workDir 中是否存在有效的可续传检查点。</summary>
public static bool HasDirectHttpCheckpoint(string workDir, string taskId);
```

---

## 2. 后端 P0 行为规范（Codex 负责）

### 2.1 路由识别与探测统一（`EngineRouter.cs`、`M3u8Core.cs`、`DirectHttpEngine.cs`）
- **扩展直链后缀白名单**：在保留现有音视频后缀基础上，覆盖常见压缩包、分卷、镜像、安装包与 AI 模型后缀：
  - 压缩/镜像：`.zip`, `.7z`, `.rar`, `.tar`, `.gz`, `.bz2`, `.xz`, `.zst`, `.iso`, `.img`, `.dmg`, `.cab`
  - 安装包/程序：`.exe`, `.msi`, `.apk`, `.deb`, `.rpm`, `.pkg`, `.appimage`
  - AI/模型/数据：`.safetensors`, `.ckpt`, `.gguf`, `.pt`, `.pth`, `.onnx`, `.bin`, `.model`, `.weights`, `.pkl`, `.h5`, `.parquet`
  - 分卷：`.part\d+\.rar`、`.z\d{2}`、`.r\d{2}`；对 `.001`~`.999` 通用数字分卷结合响应探测确认非 HTML。
- **探测与下载共用鉴权与路由**：`TryPeekContentType` / `ProbeRemoteAsync` / 实际下载统一应用 `Headers`、`CookieFile` 与 `Proxy`。
- **联合探测**：结合 `Content-Disposition: attachment`、二进制 MIME（`application/zip`、`application/x-7z-compressed`、`application/x-rar-compressed`、`application/gzip`、`application/octet-stream`、`application/x-msdownload`、`application/x-iso9660-image`、`application/vnd.*` 等）；若 `HEAD` 返回 403/405/501 等不支持状态，自动回退轻量 `GET Range: bytes=0-0` 探测。
- **拦截误下 HTML 页**：在 `DirectHttpEngine` 探测与下载时，若返回 `200 OK` 且 `Content-Type` 为 `text/html` 或 `application/xhtml+xml`（典型登录页/限流页/防盗链页），直接失败报错并提示疑似登录或限流页面，禁止落盘为目标文件。

### 2.2 文件名与分卷完整保护（`DirectHttpEngine.cs`）
- 去掉 `GuessExtension` 的短后缀长度限制（修复 `.safetensors` 被截断或强改为 `.mp4` 的问题）。
- 当 `saveName` 为空且 `PreserveOriginalFileName == true` 时：
  1. 优先取 `Content-Disposition` 中的 `filename*` / `filename`；
  2. 其次取 URL 路径最后一段完整原始文件名（完整保留 `.7z.001`、`.part1.rar`、`.tar.gz`、`.safetensors` 等多段后缀，不做 60 字符截断）；
  3. 仅清洗非法文件名字符并防御路径穿越（`..`、`/`、`\`）。
- 当 `saveName` 非空时：视为用户显式指定的文件名；若已包含明确后缀（如 `.safetensors`、`.7z.001`、`.part1.rar`、`.mp4`），不再重复附加后缀；仅当无后缀时按探测结果补后缀。
- 探测到目标文件名后，通过 `CoreProgress.FileName` 上报给前端。

### 2.3 跨重启断点续传与真正暂停/继续（`DirectHttpEngine.cs`）
- **文件命名**：使用清洗后的稳定 `TaskId` 在 `WorkDir` 生成 `.ktdl-<TaskId>.part` 与 `.ktdl-<TaskId>.state.json`。
- **检查点内容（最小化与隐私）**：仅记录恢复所需的元数据（版本号、目标文件名、总字节数、块大小、块总数、已完成块索引/位图、强 `ETag`、`Last-Modified`、原始源的主机+路径摘要），**不得写入 `Authorization`、`Cookie` 或带签名的完整 URL query**。
- **落盘顺序与崩溃安全**：每个分块数据写入 `.part` 后，再通过写临时文件 + `File.Move(..., overwrite: true)` 原子提交 `.state.json`。若在“数据已写、检查点未提交”窗口崩溃，重启后重新下载该块并覆盖写入，最终文件字节完全一致。
- **单线程 Range 续传**：即使 `DirectHttpMaxConcurrency == 1`，只要远端支持 Range 且文件超过分块阈值（或存在旧检查点），也走可续传分块路径；不支持 Range 的纯单流下载补齐实时 `BytesDownloaded` 进度上报与有限重试。
- **续传校验与换链接边界**：
  - 续传前先探测远端总长与强 `ETag` / `Last-Modified`；
  - 若源站返回 `200`（忽略 Range）、总长变化、强 `ETag` 变化，或用户更换了跨源链接且无法确认同一资源身份（跨来源时仅凭相同长度或相同 ETag 字符串不足以确认同一资源），立即放弃复用旧块，安全重置 `.part` / `.state.json` 从头下载并记日志。
- **取消/失败保留**：当 `KeepPartialOnCancelOrFailure == true` 时，取消或可恢复失败不删除 `.part` 与 `.state.json`，且在 `CoreResult` 设置 `CanResume = true` 与 `ResumableStatePath`。任务全部校验通过并原子发布目标文件后，自动清理 `.state.json`。

### 2.4 Netscape `CookieFile` 精准打通（`DirectHttpEngine.cs`、`DownloadSession.cs`）
- 解析 `settings.CookieFile`（Netscape HTTP Cookie File 格式）：
  - 区分 Host-Only（`includeSubdomains == FALSE` 且域名无前导点，仅匹配原主机）与域通配（带前导点或 `includeSubdomains == TRUE`）；
  - 严格校验 `path` 前缀、`secure`（仅 HTTPS）与 `expires` 过期时间（`0` 为会话 Cookie 有效，`< now` 忽略）；
  - 302 跨主机重定向时按跳转后的实际目标 `Uri` 重新计算匹配的 Cookie，绝不向无关第三方 CDN 泄露原站 Cookie 或 `Authorization`。

### 2.5 磁盘空间预检与磁盘错误隔离（`DirectHttpEngine.cs`）
- 预分配前按 `WorkDir` 实际所在卷检查可用空间（`DriveInfo`），续传时扣除 `.part` 当前已占字节；空间不足直接中止，返回 `IsDiskFullError = true`（不破坏已有进度）。
- 将本地磁盘写入抛出的 `IOException` 与网络读取异常彻底剥离：磁盘写满或本地文件 IO 故障**绝不进入网络块重试循环**，立即中止任务、保留检查点、返回 `IsDiskFullError = true` 与 `CanResume = true`。

### 2.6 核心回归测试项目（`m3u8-core/KTM3u8DL.Tests/`）
- 新建零外网依赖的 `net9.0-windows` 控制台测试项目 `m3u8-core/KTM3u8DL.Tests/KTM3u8DL.Tests.csproj`，直接引用 `..\KTM3u8DL\KTM3u8DL.csproj`；全部用例通过退出码 `0`，任一失败退出码 `1`。
- 使用本地 `HttpListener` 回环夹具覆盖：
  1. 路由识别与后缀保护（`.safetensors`、`.7z.001`、`.part1.rar`、`.zip`、无后缀 + `Content-Disposition`、拦截 `200 text/html` 登录页）；
  2. 跨重启断点续传（中途取消保留检查点 → 相同 `TaskId` 恢复 → SHA256 一致；含并发=1 Range 续传）；
  3. 续传安全边界（返回 `200` 回退、强 ETag 变化重置、跨源换链拒绝复用）；
  4. 崩溃窗口模拟（数据已写但检查点未提交，重启恢复后 SHA256 一致）；
  5. Netscape Cookie 作用域（Host-Only / 子域 / Secure / 过期）与 302 跨主机跳转鉴权隔离；
  6. 磁盘写入 IO 异常与网络重试隔离验证。

---

## 3. 前端 P0 行为规范（Antigravity 负责）

1. **TaskId 与落盘文件名彻底解耦**（`DownloadTaskItem.cs`、`DownloadQueueService.cs`、`NewTaskWindow`）：
   - `DownloadTaskItem` 新增稳定 `TaskId`（持久化进历史记录）；
   - 直链大文件不再强加 `_yyyyMMdd_HHmmss_q{seq}` 与 60 字符截断；新建批量任务支持“统一放入指定子目录”，保护 `.7z.001` / `.part1.rar` 分卷配对。
   - `NewTaskWindow` 增加引擎手动选择（`自动识别` / `直链多线程` / `HLS/DASH` / `yt-dlp`）与批量子目录输入框，更新浏览器 Cookie 复选框文案为“附带内置浏览器 Cookie（支持直链登录站与 yt-dlp）”。
2. **真正的暂停/继续与右键“更新链接续传”**（`MainWindow.xaml`、`MainWindow.xaml.cs`、`CoreRunner.cs`）：
   - 直链任务停止后显示“已暂停（可续传）”，提供“继续”按钮（复用原 `TaskId` 原地恢复）和“更新链接并续传”入口（用于签名链接过期场景）；
   - “删除任务”时可选清理残留 `.part` / `.state.json`（调用 `M3u8Core.CleanupDirectHttpState`）。
3. **修复 `SnifferView.ExportCookiesAsync` 域名作用域**（`SnifferView.xaml.cs`）：
   - 仅当 `c.Domain.StartsWith('.')` 时写 `TRUE`（允许子域），否则保持原主机名不强加前导点且写 `FALSE`（Host-Only）。
4. **修复队列与历史持久化硬伤**（`DownloadQueueService.cs`、`TaskHistoryService.cs`、`MainWindow.xaml.cs`）：
   - 修复 `RemovePending` 延迟 LINQ 枚举导致清空其余排队任务的 bug（先 `.ToList()`）；
   - 修复重复 `Enqueue` 重复订阅 `LineReceived`/`ProgressReceived` 事件的 bug；
   - `TaskHistoryService.Save` 改为原子写盘（写 `.tmp` 后 `File.Move(..., overwrite: true)`），并对持久化历史中的 `Authorization` / `Cookie` 请求头与常见签名 URL 参数做脱敏保护；同时持久化 `TaskId`、`EngineType`、`CanResume`。
   - `MainWindow.OnClosing` 按“停止派发 → 等待在途取消落盘检查点（有上限超时）→ 原子保存历史”收尾。
5. **统一解决方案**（`KTM3u8DL.sln`）：将 `m3u8-wpf` 与 `m3u8-core/KTM3u8DL.Tests` 纳入 `KTM3u8DL.sln`。
