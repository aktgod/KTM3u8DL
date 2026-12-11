# Direction 1 Advanced Spec: 任务级代理策略、共享 429 冷却与大文件工具

- **Plan Revision**: `r1`
- **Scope**: 方向一进阶迭代；严禁修改 `m3u8-core/KTM3u8DL/HLSLiveDownloader.cs`。

## 1. 目录所有权边界

- **Codex (`m3u8竞品`) 独占**：
  - `m3u8-core/KTM3u8DL/**`
  - `m3u8-core/KTM3u8DL.Tests/**`
- **Antigravity 独占**：
  - `docs/**`
  - `m3u8-wpf/**`
  - `m3u8-wpf.Tests/**`

## 2. 跨端共享公开契约（`namespace KTM3u8Downloader`）

### 2.1 `NetworkProxyMode` 枚举
```csharp
public enum NetworkProxyMode
{
    Inherit = 0,     // 向后兼容：沿用旧 NoProxy / Proxy 字段语义
    SystemProxy = 1, // 显式跟随系统默认代理（忽略 Proxy 字符串）
    Direct = 2,      // 显式直连，不走代理
    Custom = 3       // 显式使用 settings.Proxy 指定的自定义代理
}
```
在 `CoreSettings` 新增：
```csharp
public NetworkProxyMode ProxyMode { get; set; } = NetworkProxyMode.Inherit;
```

### 2.2 `ProxyMode` 在各引擎中的统一语义（Probe 与 Download 一致）
- `Inherit`: 若 `NoProxy == true` → 直连；否则若 `!string.IsNullOrWhiteSpace(Proxy)` → 自定义代理；否则 → 系统代理。
- `SystemProxy`: 强制使用系统默认代理（`DirectHttpEngine`: `UseProxy = true, Proxy = null`；`YtdlpEngine`: 不传 `--proxy`；`HlsDash`: `NoProxy = false, Proxy = ""`）。
- `Direct`: 强制直连（`DirectHttpEngine`: `UseProxy = false`；`YtdlpEngine`: 传 `--proxy ""`；`HlsDash`: `NoProxy = true, Proxy = ""`）。
- `Custom`: 强制使用 `settings.Proxy`；若 `string.IsNullOrWhiteSpace(settings.Proxy)`，不得静默退回直连或系统代理，必须明确报错返回失败（“已选择自定义代理但未填写代理地址”）。

## 3. Core 引擎要求（Codex 实现）

1. **同主机共享 `Retry-After` 冷却（不占全局请求槽位）**：
   - 在 `DownloadSession` 中增加按主机（`host` 不区分大小写）维护的共享冷却表（仅向后延长不缩短，合理上限如 120s）。
   - `DirectHttpEngine` 收到 `429 Too Many Requests` 且响应头包含可解析的 `Retry-After`（Delta 秒数或 HTTP Date）时，注册该有效主机的共享冷却并通过 `CoreProgress.Stage` 报告冷却状态。
   - **关键约束**：请求发起前必须**先等待主机共享冷却，再申请全局/单主机并发槽位**（冷却期间严禁占用全局请求额度，避免拖慢其他主机）；冷却等待必须响应 `CancellationToken` 立即取消。
2. **`ProxyMode` 贯通**：
   - 在 `DirectHttpEngine`（Probe / PeekEngine / Download）、`YtdlpEngine`（Probe / Download）与 `M3u8Core.BuildOptions` 中统一按上述 `ProxyMode` 语义生效。
3. **Core 回环测试（`m3u8-core/KTM3u8DL.Tests`）**：
   - 覆盖 429 `Retry-After` 同主机共享冷却：主机 A 触发冷却期间，在 `GlobalMaxConcurrentRequests = 1` 下主机 B 仍能立即完成下载（证明不占全局槽位）；验证冷却等待可被 `CancellationToken` 立即取消。
   - 覆盖 `ProxyMode`：`Direct` 模式即使填写了无效 `Proxy` 也能直连本地回环；`Custom` 模式空地址明确失败不静默直连。

## 4. WPF 界面与工具要求（Antigravity 实现）

1. **任务级网络策略显式切换**：
   - `AppSettings` / `TaskOptions` / `CoreRunner` / `TaskHistoryService` 持久化并传递 `NetworkProxyMode ProxyMode`；
   - `NewTaskWindow` 提供「网络出口（跟随全局 / 系统代理 / 直连不走代理 / 自定义代理）」下拉框，同时在 `BtnProbe_Click` 和 `BtnSubmit_Click` 保持一致，并注明 WebView2 浏览器流量为独立作用域；
   - 任务卡右键/操作区支持「切换网络策略并续传」（或修改代理策略后发起续传），**修改代理后续传自动开启 `RequireExistingCheckpointMatch = true`** 先走新出口验证原断点。
2. **大文件右键/按钮计算与比对 `SHA-256`**：
   - 仅在用户主动点击时后台异步流式计算（绝不自动计算拖慢磁盘 I/O），支持取消、复制哈希值、粘贴预期哈希即时比对并显示「匹配 / 不匹配」。
3. **拖拽与输入本地类型快速预览**：
   - 在 `NewTaskWindow` 输入框下方增加本地快速预判提示条（无需联网，实时显示输入条数及预判类型：直链大文件 / HLS·DASH 流媒体 / 网站视频 / 本地文件）。
