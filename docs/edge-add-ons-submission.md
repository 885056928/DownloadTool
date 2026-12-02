# Microsoft Edge Add-ons 提交资料

## 商店介绍

- **名称** 下载工具 · 浏览器助手
- **版本** 1.1.0
- **可见性** Public
- **建议分类** Productivity
- **扩展图标** `BrowserExtension/icon.png`（256 × 256 PNG）

### 简体中文商店详情

下载工具 · 浏览器助手把 Microsoft Edge 里的下载任务发送到同一台电脑上的 DownloadTool 桌面客户端。你可以右键点击可直接下载的文件链接、图片或媒体，再选择「使用下载工具下载」。之后在客户端的任务列表查看下载进度、速度和保存位置。客户端还提供批量下载、文件分类和多线程设置，并对符合条件的文件提供断点续传。

使用本扩展需要 Windows 上的 DownloadTool 桌面客户端 v1.1.0 或更新版本。目前提供 Windows x64 发布包。请先解压并运行客户端，从客户端复制本机 RPC 密钥，在扩展面板中粘贴并点击「测试并保存」。

想直接左键下载时，可以在扩展面板打开「自动接管下载」，并按浏览器提示授予下载管理权限。该功能默认关闭。开启后，客户端确认接收符合条件的公开下载任务，Edge 才会取消原任务。客户端离线、无法读取文件或拒绝接收时，Edge 会继续原来的下载。自动接管适用于客户端可独立访问且大小已知的 HTTP 或 HTTPS 文件。你可以随时关闭该开关。

Windows x64 客户端下载 https://github.com/885056928/DownloadTool/releases/tag/v1.1.0

## 权限用途和数据说明

| 权限 | 用途 |
| --- | --- |
| `contextMenus` | 在 HTTP 或 HTTPS 下载链接、图片和媒体的右键菜单提供手动发送入口。 |
| `storage` | 在当前浏览器配置中保存本机 RPC 密钥和自动接管开关，在浏览器会话中保存最近的操作结果。 |
| `alarms` | 为交接中暂时暂停的下载安排恢复，防止扩展后台中断时原任务一直暂停。 |
| 可选 `downloads` | 用户开启自动接管时才请求。读取新下载的地址、状态和大小，协调浏览器原任务的暂停、取消和恢复。 |
| `http://127.0.0.1/*` | 仅用于同机 DownloadTool 客户端。代码固定访问 `http://127.0.0.1:16880/jsonrpc`，以验证配对或发送任务。 |

扩展执行的脚本全部随 ZIP 打包。RPC 密钥存储在当前浏览器配置中，下载地址和大小只经本机回环端点交给客户端。客户端向下载来源获取文件并保存到用户选择的目录。按实际本机处理行为填写 Partner Center 的数据用途声明。

- [隐私政策](https://github.com/885056928/DownloadTool/blob/main/PRIVACY.md)
- [技术支持](https://github.com/885056928/DownloadTool/issues)

## 审核测试说明

### Notes for certification

**Test environment** Windows x64 and Microsoft Edge. The extension requires the DownloadTool desktop client on the same PC. No cloud account is required. The pairing key is generated on the reviewer’s own machine and can be copied from the client.

1. From https://github.com/885056928/DownloadTool/releases/tag/v1.1.0 download `DownloadTool-v1.1.0-win-x64.zip`, extract the entire archive, and start `DownloadTool.exe`. The desktop status will show `本机服务已就绪` (Local service ready). Click `复制 RPC 密钥` (Copy RPC key).
2. Open the submitted extension's toolbar panel. Paste the local key and click `测试并保存` (Test and save). Expect `连接成功，密钥已保存。` (Connected and key saved).
3. On https://learn.microsoft.com/en-us/sysinternals/downloads/procmon, right-click **Download Process Monitor**, then choose `使用下载工具下载` (Download with DownloadTool). Confirm `ProcessMonitor.zip` appears in the desktop client and reaches `100%` and `已保存` (Saved).
4. In the extension panel, enable `自动接管下载` (Automatic download handoff) and grant the optional download-management permission. Reopen the panel after granting permission if Edge closes it. Directly left-click **Download Process Monitor**. A successfully handed-off download appears as a new desktop task and is saved in the selected folder. A numeric suffix may be added when a file already exists. If a fast browser download finishes before handoff, repeat with the larger Windows x64 ZIP linked in step 1.
5. To test fallback, exit the desktop app while leaving the extension's handoff switch enabled. Directly click the official download again. Confirm Edge can finish the original download. With the client running again, switch off automatic handoff and confirm the right-click action is still available.

**Local connection** `http://127.0.0.1:16880/jsonrpc` accepts the per-installation RPC key. The extension uses this loopback connection to reach the reviewer’s own desktop client.

### 中文审核步骤

1. 从上方 GitHub Releases 下载 Windows x64 客户端 ZIP，完整解压并启动 `DownloadTool.exe`。等待本机服务就绪，复制 RPC 密钥。
2. 在扩展面板粘贴密钥，点击「测试并保存」，确认连接成功。
3. 打开上方微软 Process Monitor 下载页，右键发送文件。确认桌面客户端显示 `100% · 已保存`。
4. 开启自动接管并允许管理下载，然后左键点击同一链接。确认桌面端新增一条任务并保存文件。同名文件会添加编号。浏览器提前完成小文件时，可以用较大的客户端 ZIP 复测。
5. 退出桌面端，保持自动接管打开，再次左键下载，确认 Edge 可继续原任务。重新打开客户端，关闭自动接管，确认右键发送仍可用。
