# Direction 1 MVP Spec: 嗅探工作台与大文件任务恢复闭环

- **Plan Revision**: `r1`
- **Base Commit**: `090bd09`
- **Scope**: 仅覆盖方向一 MVP 首版；严禁修改 `m3u8-core/KTM3u8DL/HLSLiveDownloader.cs`。

## 1. 目录所有权边界

- **Codex (`m3u8竞品`) 独占**：
  - `m3u8-core/KTM3u8DL/**`
  - `m3u8-core/KTM3u8DL.Tests/**`
- **Antigravity 独占**：
  - `docs/**`
  - `m3u8-wpf/**`
  - `m3u8-wpf.Tests/**`

## 2. 跨端共享公开契约（`namespace KTM3u8Downloader`）

### 2.1 `CoreFailureKind` 枚举
在 `m3u8-core/KTM3u8DL/M3u8Core.cs`（或同命名空间独立文件）新增：
```csharp
public enum CoreFailureKind
{
    None = 0,
    Unknown = 1,
    Canceled = 2,
    AuthOrExpired = 3,      // 401/403/410 等鉴权失效或签名链接过期
    RateLimited = 4,        // 429 限流
    DiskOrIo = 5,           // 磁盘空间不足或本地文件 IO 故障
    Network = 6,            // 超时、断网、连接中断、5xx
    ResourceMismatch = 7    // 换链续传时目标资源与原断点校验不符
}
```

### 2.2 `DirectHttpCheckpointInfo` 只读查询快照
```csharp
public sealed class DirectHttpCheckpointInfo
{
    public string FileName { get; set; } = "";
    public long DownloadedBytes { get; set; }
    public long TotalBytes { get; set; }
    public int CompletedChunks { get; set; }
    public int TotalChunks { get; set; }
}
```
在 `M3u8Core` 新增静态方法：
```csharp
public static DirectHttpCheckpointInfo GetDirectHttpCheckpointInfo(string workDir, string taskId)
```
- 无有效检查点或 `taskId` 为空时返回 `null`。
- `DownloadedBytes` 按 `DirectHttpCheckpoint` 中所有已完成分块的实际 `ChunkLength(i)` 累加计算，不超过 `TotalBytes`。

### 2.3 `CoreResult` 新增字段（向后兼容默认值）
```csharp
public CoreFailureKind FailureKind { get; set; } = CoreFailureKind.None;
public int? HttpStatusCode { get; set; }
public long ResumableBytes { get; set; }
public long ResumableTotalBytes { get; set; }
```

### 2.4 `CoreSettings` 新增字段
```csharp
/// <summary>
/// 为 true 且本地存在有效直链检查点时，要求新链接必须通过原断点资源校验；
/// 若资源不符或无法验证，必须保留原检查点与 .part 文件不被覆盖/删除，并返回 CoreFailureKind.ResourceMismatch。
/// </summary>
public bool RequireExistingCheckpointMatch { get; set; }
```

## 3. Core 引擎行为要求（Codex 实现）

1. **`DirectHttpEngine` 换链续传安全保护**：
   - 当 `settings.RequireExistingCheckpointMatch == true` 且本地存在有效检查点时：
     - 如果探测/验证阶段确认新链接与原检查点不兼容（长度不一致、ETag/Last-Modified 冲突、服务器不支持 Range、或缺少可校验标识导致不能安全续传），**严禁调用 `paths.Reset()` 或覆盖 `.part`/`.state.json`**。
     - 立即返回：`Success = false`、`CanResume = true`、`FailureKind = CoreFailureKind.ResourceMismatch`、`ResumableBytes` 与 `ResumableTotalBytes` 填入原检查点字节数、`Message` 给出清晰的中文不符原因（例如“新链接文件大小与原断点不一致，已保留原有断点”）。
   - 当新链接与原检查点兼容（例如签名参数刷新后的同一文件），正常继续写入原 `.part` 并完成发布。
2. **结构化失败分类与字节统计**：
   - `DirectHttpEngine` 在所有失败/取消返回路径中，准确填充 `FailureKind`、`HttpStatusCode`（若有）、`CanResume`、`ResumableBytes`、`ResumableTotalBytes`：
     - 401 / 403 / 410 → `CoreFailureKind.AuthOrExpired`
     - 429 → `CoreFailureKind.RateLimited`
     - 磁盘满 / 本地写盘 IO → `CoreFailureKind.DiskOrIo`
     - 超时 / 网络中断 / 5xx → `CoreFailureKind.Network`
     - `ct.IsCancellationRequested` → `CoreFailureKind.Canceled`
3. **Core 回环回归测试（`m3u8-core/KTM3u8DL.Tests`）**：
   - 覆盖 403/410 返回 `AuthOrExpired` + `HttpStatusCode` + `CanResume == true` + `ResumableBytes > 0`；
   - 覆盖 `RequireExistingCheckpointMatch == true` 时换新签名链接续传成功；
   - 覆盖 `RequireExistingCheckpointMatch == true` 时换不同资源/长度不符返回 `ResourceMismatch`、`CanResume == true`，且原检查点与 `.part` 内容完好保留；
   - 覆盖 `M3u8Core.GetDirectHttpCheckpointInfo` 准确返回已保留字节与总字节。

## 4. WPF 界面与恢复闭环要求（Antigravity 实现）

1. **嗅探智能降噪与清理竞态修复**：
   - `SniffedMediaItem` 区分疑似零散分片（如 `.m4s` / 初始化或媒体分片模式，不对 `.ts` 一刀切隐藏）与主资源，记录 `PageTitle` / `SourcePageUrl`；
   - `SnifferView` 支持按来源页面分组视图 + 默认折叠疑似分片，提供「查看原始捕获」切换开关；
   - 修复 `Core_DownloadStarting` 异步 `GetCookiesAsync` 返回后在清空列表/清理/销毁窗口时可能重新入列的竞态，并在 `m3u8-wpf.Tests` 中补充非空列表与延迟回调回归测试。
2. **任务卡「恢复说明」**：
   - `DownloadTaskItem` 与 `TaskHistoryRecord` 持久化 `SourcePageUrl`、`FailureKind`、`HttpStatusCode`、`ResumableBytes`、`ResumableTotalBytes`；
   - 根据当前状态和 `FailureKind` 动态生成人话 `RecoveryHint`（如 `已保留 3.2 GB / 5.0 GB · 链接已过期 (403) · 可回来源页重新捕获`）。
3. **回来源页重新捕获 → 用户确认 → 校验续传**：
   - 任务卡在可恢复且有 `SourcePageUrl`（或直链暂停/失败）时提供「回来源页重抓」按钮；
   - 跳转嗅探页并导航到来源页，顶部展示「正在为任务 XXX 重新捕获链接（取消）」引导条；
   - 捕获条目在重抓模式下显示「用于续传」按钮，用户点击确认后调用队列以新 URL/Headers/Cookie + `RequireExistingCheckpointMatch = true` 发起续传；校验失败保留原断点并在任务卡显示原因。
