# 无干扰的本机控制通道（0.4.5）

客户端提供命名管道 `FennecMomo.ResourceManager.Control.v1.<PID>`，以 `CurrentUserOnly` 限制为当前 Windows 用户。不新增 TCP/HTTP 监听端口，不需要截图、鼠标、键盘或激活窗口。反馈服务端不在此通道的控制范围内。

## 命令行

### 固定客户端安装目录（1.0.0 部署约定）

Windows 客户端统一安装至 `%LOCALAPPDATA%\Programs\ResourceManager\ResourceManager.exe`。桌面快捷方式、开机启动和 Codex 的 `resource-manager` MCP 使用同一路径。应用内更新已按当前进程路径覆盖，因此从固定目录启动后继续原地更新。

开发交付将成品构建到 `dist/client-staging`，先通过控制通道正常退出客户端，再运行 `./scripts/install-desktop-shortcut.ps1 -SourceExe ./dist/client-staging/ResourceManager.exe`。脚本要求显式提供成品，校验复制前后 SHA-256 并更新快捷方式；不再默认安装历史 `dist/win-x64`。之后使用下述 Restart 命令启动固定路径并验证 ready、版本和实际路径，核对 MCP 注册，成功后清理暂存成品。用户已授权脚本在核对路径和 `--mcp` 参数后终止占用安装 EXE 的 MCP 宿主；桌面客户端仍优先正常退出。脚本不删除资料、不操作服务端。

在仓库根目录的 PowerShell 中运行：

```powershell
# 只读状态；旧版会返回 control_unavailable，不会唤醒窗口
./tools/client-control.ps1 -Action Status

# 1.9.0 起只读诊断已连接或列表中已知的服务器，可传 -ServerId 指定服务器 ID 或绑定 ID
./tools/client-control.ps1 -Action DiagnoseServer -ClientProcessId 12345

# 正常退出指定客户端，保存反馈草稿并停止共享、下载等服务
./tools/client-control.ps1 -Action Shutdown -ClientProcessId 12345

# 等旧进程正常退出，再后台启动新版并核对路径、版本、共享服务状态
./tools/client-control.ps1 -Action Restart -ClientProcessId 12345 `
  -ExecutablePath "$env:LOCALAPPDATA\Programs\ResourceManager\ResourceManager.exe"
```

多实例时必须指定 PID。没有运行中的客户端时，`Restart` 可以直接后台启动指定版本。仅查询状态不会停止进程、打开主窗口或修改设置。

`shutdown` 遇到未保存设置、正在发布资源或正在准备私发副本会返回拒绝原因，不显示确认弹窗、不丢弃编辑、不强杀。其他下载沿用客户端正常退出时的暂停和保存逻辑。启动返回成功需要从新进程读回匹配的 EXE 路径、版本和 `ready: true`，不能仅凭启动命令成功判断。

旧版 EXE 在运行时无法凭新文件获得管道能力。脚本发现旧版没有通道会保留它并明确报错；需要先经过一次正常退出和新版启动，此后的切换即可使用通道。不能为迁就旧版退回桌面自动化；必要的进程终止依照 AGENTS.md 的用户授权，核对身份并报告未保存内容风险。

## 后台启动

`ResourceManager.exe --background` 使用正常 Windows 桌面数据环境、从托盘启动，不激活已运行的实例。0.6.5 起，未初始化或数据库缺失时自动初始化，缺表时兼容补齐；数据库无法使用时保留旧文件并在 `%LOCALAPPDATA%\ResourceManager.recovery` 下新建 `recovered-<唯一标识>` 子目录，成功后更新引导配置。引导配置缺失或损坏时尝试默认资料位置。存在待处理迁移或无法创建可写资料时，以非零退出码结束并记录日志，不弹出存储选择窗口；正常交互启动可以选择新目录继续。

后台启动只改变启动和管理方式；应用正常运行期间由用户启用的聊天通知等功能保持原行为。

## 协议

使用 UTF-8（无 BOM）、单行 JSON 请求和响应，一次连接一个请求：

```json
{"protocol":1,"command":"status","processId":12345}
```

接受 `status`、`shutdown`、`connectLan` 和 `diagnoseServer`。版本和目标 PID 必须匹配，请求最多 4096 字符。请求读取和普通应答有 5 秒期限，连接和诊断应答最长 20 秒。诊断仅接受已知服务器的标识，不接受任意地址。返回 `failed`、`summary` 和 `copyText`，不包含会话令牌或密钥。没有激活窗口、任意执行脚本或任意文件读写命令。

1.6.3 起可明确指定要添加的局域网服务。命令会重新发现目标，要求 IP、业务端口、服务器 ID 同时匹配，再调用与界面相同的登记流程。成功后保存并启动该连接，不替换其他已保存的服务器。已添加的服务器请使用客户端的“重新连接”。

```powershell
./tools/client-control.ps1 -Action ConnectLan -ClientProcessId 12345 -ServerAddress 'http://192.168.1.23:37644' -ServerId '11111111222233334444555555555555'
```

响应字段：`success`、`error`、`data`。状态包括实际 EXE、版本、数据目录、共享服务状态、窗口是否可见、当前页面、未保存设置、私发副本准备状态、活动下载数、公开资源数及设备数。它不返回聊天正文、文件内容、令牌或密钥。

0.4.8 增加 `unreadChatMessages`（总未读数，包含静音会话）和 `chatTrayFlashing`（是否存在触发托盘闪烁的非静音未读）。均为只读汇总，不会改变已读状态或触发提醒。

0.5.0 增加 `publishingResources`（是否正在发布文件或文件夹）；发布期间拒绝后台退出，返回 `publishing_resources`，避免打断副本写入。

1.1.3 起，`preparingPrivateResource` 也包括聊天剪贴板图片的编码和副本准备；此时后台退出返回 `preparing_private_resource`。正常退出会取消并等待这项准备结束，再清理本次生成的临时图片。

退出确认先写回管道，再进入应用既有的 `ExitAsync`。`unsaved_settings`、`preparing_private_resource`、`publishing_resources`、`unsupported_command`、`invalid_protocol_or_process`、`invalid_request`、`handler_failed` 都是机器可读失败原因。

## 验证

1.1.0 状态增加 `aiRequests`（待批、查找中、复制中的请求数）和 `aiCodexConfigured`（已配置 CLI 路径是否存在）。退出会取消本机 AI 子进程与正在准备的结果副本，不自动重放。该状态不会批准任何请求或扩大目录授权。

协议回归覆盖目标校验、命令白名单、大小限制、非法 JSON、空闲连接超时、异常恢复、拒绝退出和退出应答顺序。隔离 WPF 验证使用真实 `MainWindow` 控制处理器，全程不调用 `Show()`：查询返回 `windowVisible: false`；修改隔离昵称后拒绝退出；还原后正常退出。测试不启动发现服务，不接触用户资料，也不抢焦点。

0.6.1 状态新增 `servers`、`connectedServers` 和 `editingServer`；服务器编辑/切换进行中拒绝后台退出，错误为 `editing_server`。正常退出会先取消在线名单长轮询，并尽力通知各服务器离线。
