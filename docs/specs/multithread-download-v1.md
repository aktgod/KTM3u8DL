# KTM3u8DL 多线程下载升级接口契约（v1）

- **plan_revision**: `r1`
- **工作区根目录**: `e:\antiwb`
- **目录所有权**:
  - 后端（Codex / `KTM3u8DL-后端`）：`e:\antiwb\m3u8-core\KTM3u8DL\**`
  - 前端与联调（Antigravity）：`e:\antiwb\m3u8-wpf\**`
  - 本契约文档：`e:\antiwb\docs\specs\multithread-download-v1.md`（由 Antigravity 维护）
- **明确排除**：不修改 `HLSLiveDownloader.cs`，本轮不涉及直播流多线程。

---

## 1. `CoreSettings` 新增可选字段（`KTM3u8Downloader`）

保持向后兼容（全部为可空类型，`null` 时沿用旧配置行为）：

```csharp
public int? DirectHttpMaxConcurrency { get; set; }        // 1~32，前端默认 8
public int? HlsVodMaxConcurrency { get; set; }            // 1~32，显式设置时优先于 MaxThreads/MinThreads/minT.txt
public int? YtdlpConcurrentFragments { get; set; }        // 1~16，映射 yt-dlp -N；null 时不传 -N
public long? YtdlpSpeedLimitBytesPerSecond { get; set; }  // >0 时映射 yt-dlp --limit-rate；0 或 null 不限速
```

---

## 2. 共享核心会话与全局调度（`M3u8Core`）

在 `KTM3u8Downloader` 命名空间新增 `CoreSessionOptions`：

```csharp
public sealed class CoreSessionOptions
{
    public int GlobalMaxConcurrentRequests { get; set; } = 16;   // 1~64
    public int PerHostMaxConcurrentRequests { get; set; } = 8;   // 1~32
    public long GlobalSpeedLimitBytesPerSecond { get; set; } = 0; // 0 = 不限速
}
```

在 `M3u8Core` 新增静态方法（保留现有 `M3u8Core.Download(...)` 签名不变）：

```csharp
public static void ConfigureSession(CoreSessionOptions options);
public static CoreSessionOptions GetSessionOptions();
```

### 调度要求
- `DirectHttpEngine` 与 `HlsVod` 点播（含初始化片段与分片重试请求）统一从全局共享会话申请**全局请求额度**与**单主机请求额度**。
- 读流阶段统一使用共享令牌桶进行 `GlobalSpeedLimitBytesPerSecond` 限速（`0` 表示不限速；限速等待不得误触发网络停滞超时）。
- 支持运行时调用 `ConfigureSession` 动态生效：调高额度立即唤醒等待者；调低额度让在途请求自然完成，暂停新增发放直到回落至新上限。

---

## 3. `CoreProgress` 扩展字段（`KTM3u8Downloader`）

保留全部已有字段，新增以下字段：

```csharp
public string Engine { get; set; } = "";            // "DirectHttp" | "HlsVod" | "Ytdlp" | ""
public int? ActiveRequests { get; set; }            // 当前在途请求数（yt-dlp 无法观测时为 null）
public int? EffectiveConcurrency { get; set; }      // 当前有效并发上限（yt-dlp 为 null）
public long? BytesPerSecond { get; set; }           // 近期实际读取速度 (B/s，可含重传)
public int? PendingChunks { get; set; }             // 等待首次下载的块/片数
public int? RetryingChunks { get; set; }            // 等待或正在重试的块/片数
public int? FailedChunks { get; set; }              // 重试耗尽失败的块/片数
public string LastError { get; set; } = "";         // 最近一次脱敏错误摘要（去除签名 query 等）
```

> 约定：`BytesDownloaded` 统计**已确认的有效下载字节数**，同一块重试时不得重复累加。

---

## 4. 后端核心行为清单

1. **DirectHttpEngine (`Engines/DirectHttpEngine.cs`)**
   - 共享区间队列 + 空闲槽位按需领块（切片数多于并发槽位），支持块级独立重试（带上限退避）与读取停滞超时。
   - 严格校验 `206 Partial Content`、`Content-Range` 起止/总长及实际读取字节数；有强 `ETag` 时校验同次下载资源版本一致。
   - 服务端忽略 Range 返回 `200` 时，安全收齐/退出所有分块请求后回退单流从头下载。
   - 全部块校验完成后在目标目录通过临时文件重命名原子发布。
2. **HLS/DASH 点播 (`DownloadManager.cs`, `SalvageApi.cs`)**
   - 修复 `DownloadManager` 混合有/无字节范围分片时复用 `Downloader` 的范围漏设/串用问题。
   - 修复 `SalvageApi` 补下载初始化片段丢失 `EXT-X-MAP` 字节范围的问题并校验响应。
   - 支持 `HlsVodMaxConcurrency` 并接入全局会话额度与共享限速。
3. **YtdlpEngine (`Engines/YtdlpEngine.cs`)**
   - 接通 `YtdlpConcurrentFragments`（`-N`）与 `YtdlpSpeedLimitBytesPerSecond`（`--limit-rate`）。
