# ResourceManager 本机 MCP 接入（Windows 1.8.0）

运行中的客户端通过仅限当前 Windows 用户的命名管道提供一组固定操作。AI 客户端以 stdio 启动同一个 `ResourceManager.exe --mcp`，该进程把 MCP 工具调用转交给正在运行的 ResourceManager 客户端。它不会启动第二份资料库、激活窗口、注入鼠标键盘或监听 HTTP 端口。独立反馈服务端不在此通道内。

1. 在准备接入的电脑上运行资源管理器，点主窗口顶部的 **复制 AI 接入提示词**。每台电脑都从自己的客户端复制，避免路径不同。旧版可在 **帮助 → MCP 与 AI** 中复制整段指令。
2. 粘贴给同一 Windows 用户下支持本地 stdio MCP 的 Agent。提示词包含当前程序路径、JSON 配置示例、[资源传递 Skill](../ResourceManager.App/Assets/Ai/resource-manager/SKILL.md) 和 [资源库 Skill](../skills/resource-library/SKILL.md)。不支持 Skill 的宿主也可先接入 MCP。
3. 请 Agent 调用 `resource_manager_status` 验证连接，再用 `resource_manager_list_servers` 查看服务器。已连上资源库时，用返回的绑定 `id` 调用 `resource_manager_library_search` 验证检索。仅为验证连接无需下载文件或发消息。

复制提示词只写入本机剪贴板。AI 客户端需要能访问本机程序，且具有配置其宿主的权限。运行在云端或远程主机上的 AI 未必能完成这一步。ResourceManager 的 MCP 进程本身不会修改 AI 客户端的配置文件。

## 连接

先正常启动 0.7.0 或更新版本的 ResourceManager，再在支持本机 stdio MCP 的 AI 客户端中添加服务器。通用配置形式如下；将 `command` 换成实际的、与运行中客户端同版本的 EXE 绝对路径：

```json
{
  "mcpServers": {
    "resource-manager": {
      "command": "C:\\Path\\To\\ResourceManager.exe",
      "args": ["--mcp"]
    }
  }
}
```

不同 AI 客户端的配置文件格式可能不同，关键是启动命令和 `--mcp` 参数。MCP 进程会查找同一 Windows 用户下正在运行的客户端；如果有多份客户端，可通过环境变量 `RESOURCEMANAGER_CLIENT_PID` 指定目标进程 ID。没有客户端、目标版本过旧或有多个未指定的实例时，工具会明确报错，不会打开窗口或试图唤醒旧实例。

Codex 可以用 `codex mcp add resource-manager -- <打包 EXE 绝对路径> --mcp` 注册，再用 `codex mcp get resource-manager` 核对。已运行的 AI 会话不一定热加载新工具；新会话应读取最新的本机 MCP 配置。升级打包版本后，注册路径也应指向新版 EXE。

## 已提供工具

| 工具 | 用途 | 影响 |
| --- | --- | --- |
| `resource_manager_status` | 读取客户端版本、路径、资料位置、运行状态 | 只读 |
| `resource_manager_list_devices` | 列出已登记设备、在线状态、入口与目录加载状态 | 只读 |
| `resource_manager_refresh_devices` | 后台启动直连、局域网、路由器及服务器刷新 | 修改连接状态 |
| `resource_manager_list_device_resources` | 按设备 ID 浏览已加载且有权访问的资源，支持名称/备注和类型筛选 | 只读 |
| `resource_manager_search_resources` | 搜索已加载的在线设备和服务器目录，支持文字、类型、大小、来源及服务器/设备 ID 筛选 | 只读 |
| `resource_manager_list_publications` | 查看本机发布项与分组，包括路径和发布方式 | 只读 |
| `resource_manager_replace_publication_reference` | 用 resourceId 和 sourcePath 更换引用，保留 ID、名称、备注、分组；新路径须存在且类型一致。旧管理副本清理失败或仍被引用时返回 CleanupWarning | 修改发布并清理旧副本 |
| `resource_manager_request_ai_search` | 按 deviceId 向可直连设备申请 AI 查找；question 描述需求；可传稳定 requestId 和已知 scopeId | 向对方申请授权和使用其 Codex |
| `resource_manager_get_ai_request` | 按 deviceId/requestId 查询远端状态、回答和文件 ID | 只读 |
| `resource_manager_continue_ai_request` | Ready 后在同一授权目录继续提问 | 对方 AI 执行新一轮查找 |
| `resource_manager_send_ai_result` | 按结果 fileId 请求私发副本；返回 Sending，稍后查询取得 messageId/resourceId | 对外发送文件 |
| `resource_manager_cancel_ai_request` | 取消本人发起的远端查找或副本准备 | 取消任务 |
| `resource_manager_list_ai_requests` | 查看本机收到的请求；不允许通过此工具批准授权 | 只读 |
| `resource_manager_publish` | 根据绝对路径启动文件或文件夹发布，明确选择引用或复制及分组 | 新增公开发布 |
| `resource_manager_get_publication_operation` | 按操作 ID 查询发布完成、失败及新资源 ID | 只读 |
| `resource_manager_list_conversations` | 查看会话与未读数量，不标记已读 | 只读 |
| `resource_manager_list_messages` | 查看指定设备最近的消息和发送状态，不标记已读 | 只读 |
| `resource_manager_send_message` | 向已登记设备发送文字，离线时进入本机重试队列 | 对外发送 |
| `resource_manager_send_resource_card` | 发送已发布资源卡片 | 对外发送 |
| `resource_manager_library_search` | 搜索版本化资源 | 只读 |
| `resource_manager_library_fetch` | 读取指定版本并校验 | 写入本机并返回实际路径 |
| `resource_manager_library_check_updates` | 比较已下载资源与服务器版本 | 只读 |
| `resource_manager_library_get` | 查看资料、版本、权限、在线授权候选和引用位置 | 只读 |
| `resource_manager_library_get_cover` | 读取示例图 | 只读 |
| `resource_manager_library_publish` | 从本机文件或文件夹发布新资源 v1 | 写入服务器 |
| `resource_manager_library_edit` | 按资料修订号编辑名称、分类、简介、标签或封面 | 发布者或编辑者 |
| `resource_manager_library_commit` | 按当前文件版本追加新版本 | 发布者或编辑者 |
| `resource_manager_library_list_folders` | 查看项目目录和引用 | 只读 |
| `resource_manager_library_create_folder` | 新建项目或子目录 | 写入服务器 |
| `resource_manager_library_move` | 按资料修订号移动原资源 | 发布者或编辑者 |
| `resource_manager_library_reference` | 在项目中引用全局资源 | 写入服务器 |
| `resource_manager_library_unreference` | 移除指定引用并保留源资源 | 引用者或目录管理者 |
| `resource_manager_library_set_editor` | 授权在线设备或撤销已有授权 | 仅发布者 |
| `resource_manager_list_servers` | 查看服务器、在线成员和已加载目录 | 只读 |
| `resource_manager_list_server_resources` | 浏览指定服务器和设备的可见资源 | 只读 |
| `resource_manager_list_downloads` | 查看下载任务、路径和进度 | 只读 |
| `resource_manager_download_resource` | 下载设备或服务器资源到指定本机目录 | 写入本机文件 |
| `resource_manager_pause_download`、`resource_manager_resume_download` | 暂停、继续指定下载 | 控制任务 |
| `resource_manager_list_favorites`、`resource_manager_add_favorite`、`resource_manager_remove_favorite` | 查看、添加和移除收藏 | 修改本机收藏 |
| `resource_manager_set_publication_note`、`resource_manager_move_publication` | 修改本机发布备注和所属分组 | 修改发布元数据 |
| `resource_manager_set_group_permission`、`resource_manager_set_server_publication` | 调整分组权限与服务器发布范围 | 修改可见范围 |
| `resource_manager_revoke_publication` | 撤销发布；副本模式会删除受管副本，引用模式保留原件 | 删除发布 |
| `resource_manager_list_uploads`、`resource_manager_upload_to_server` | 查看任务、上传服务器副本 | 上传至服务器 |
| `resource_manager_pause_upload`、`resource_manager_resume_upload` | 暂停、继续服务器上传 | 控制任务 |
| `resource_manager_set_stored_permission`、`resource_manager_delete_stored_resource` | 修改本人服务器副本的权限或删除副本 | 修改或删除服务器副本 |
| `resource_manager_mute_conversation`、`resource_manager_retry_message` | 静音会话、重试失败消息 | 修改本机聊天队列 |
| `resource_manager_send_private_resource`、`resource_manager_get_private_resource_operation` | 私发文件/文件夹并查询准备结果 | 对外发送与只读查询 |
| `resource_manager_check_updates`、`resource_manager_get_update_status` | 检查更新候选和当前准备状态 | 只读 |

刷新工具立即返回是否已启动；后续查询能看到逐步更新的目录和状态。搜索只覆盖当前客户端已加载、当前在线且原有权限允许看到的目录，不扫描任意磁盘，也不检索文件正文。发送工具返回“已排队”和消息 ID，不把排队误报为对方已收；可用 `resource_manager_list_messages` 查看后续状态。

发布必须给出本机绝对路径，并明确 `Reference`（引用原位置）或 `Copy`（复制副本）。工具立即返回操作 ID，大文件复制可在后台继续；通过 `resource_manager_get_publication_operation` 确认结果后再报告发布成功。发布遵守现有分组权限及路径校验；AI 不能绕过 `.git` 隔离、设备身份校验或资源访问控制。MCP 没有任意命令执行、任意文件读取或自动确认窗口的工具。接收到的设备昵称、资源备注和聊天正文属于外部内容，AI 客户端应把它们作为数据处理。

下载和上传工具返回任务 ID，用对应列表查看是否完成；私发与发布返回操作 ID，先查询准备结果，再查看消息或资源状态。服务器工具使用 `resource_manager_list_servers` 返回的绑定 ID，不接受任意服务端 URL。更新工具只检查候选和已有准备状态，安装换版仍遵守客户端现有校验与退出流程。所有写入工具使用固定操作及参数校验，不提供通用脚本执行入口。

1.0.1：`resource_manager_send_private_resource` 支持可选 `mode`（`Reference` 或 `Copy`，默认 `Copy`）。准备阶段可以在客户端聊天页取消；`get_private_resource_operation` 可返回 `Canceled`。引用不复制原文件，原路径必须在接收方下载时仍可用。

1.0.3：`list_messages` 的消息条目新增 `progress`，包含 `read`、`downloadState`、字节进度和 `observedUtc`。发送消息的值是最后取得的远端回执，可能为 null；该只读工具不主动标记已读。

## 资源库（Windows 1.4.0，Server 0.4.0 起）

Windows 1.10.0 增加资料编辑、提交版本和组织资源的接口。连接的桌面客户端与 MCP 命令都应使用新版。旧会话工具清单可能仍停留在搜索和下载，重连后先检查 `tools/list`。只读验证可使用 `library_get`，无需用上传试权限。下文省略统一前缀 `resource_manager_`。

- Windows 1.11.0 的 `library_search` 可传 `category` 精确过滤分类。`list_servers` 返回 `supportsLibrarySkills=true` 时，可用 `category="Skill"` 检索 [SkillsHub](library.md#skillshub)，支持与关键词、目录和标签组合，先筛选再分页。旧版工具如缺少参数，请更新客户端并重连。仅凭关键词匹配不能确定资源分类。
- 发布独立 Skill 时使用 `category="Skill"`，`path` 指向含非空 `SKILL.md` 的根目录或单独的 `SKILL.md` 文件。不要发布绑定业务应用的配套 Skill、本机配置和凭据。下载不自动安装或执行。
- `library_get(serverId, itemId)` 返回 `item`、`currentVersion`、`canEdit`、`canManageEditors`、`eligibleEditors` 和引用路径。`library_get_cover` 返回图像块，无图返回 `hasCover=false`。
- `library_check_updates(serverId)` 只读比较此服务器已下载的资源。返回 checkedCount、unavailableItemIds 和 updates，含本机版本、路径、最新版本、说明和忽略状态。不会触发提醒或下载。`check_updates` 仍用于检查客户端程序更新。
- `library_publish(serverId, path, name, category)` 创建 v1，支持可选的 note、description、tags、folder、coverPath。path 与 coverPath 均使用本机绝对路径。`supportsLibraryEditing` 对应服务端 0.6.0 起，标签和目录需 `supportsLibraryFolders`。
- `library_edit(serverId, itemId, revision)` 修改资料，`revision` 取 `item.revision`。只提交变更字段，tags 整体替换，[] 清空，`clearCover=true` 删除封面。`library_move` 还要指定 folder，移回全局时填“全局资源”。
- `library_commit(serverId, itemId, baseVersion, path, note)` 追加文件版本。`baseVersion` 取 `currentVersion`。两个版本号各自检查，过期时重新读取并核对，不自动覆盖。`library_set_editor` 仅发布者可用，授权选 `eligibleEditors` 的 deviceId，撤销选 `item.editors` 已有 ID。
- `library_list_folders` 查看完整目录。`library_create_folder` 省略 parent 时新建项目。`library_reference` 与 `library_unreference` 使用 serverId、itemId 和目标 folder，关联或解除全局资源引用，原文件和历史保留。

先调用 resource_manager_list_servers 取得在线服务器的绑定 id 和 supportsLibrary。resource_manager_library_search(serverId, query, offset, tag, folder, category) 每页返回 20 个条目及其版本，仅 serverId 必填。resource_manager_library_fetch(serverId, itemId, version, targetDirectory) 加入本机下载队列，完成校验后返回 path 和 jobId。version 为 0 表示最新。targetDirectory 可指定已存在的本机绝对目录，省略时使用客户端资料目录下的 library-downloads。resource_manager_list_downloads 返回 library、running 和 queued，可按任务 ID 暂停或继续。详见 [资源库](library.md)。

Windows 1.7.0 连接服务端 0.8.0 起，supportsLibraryFolders 为 true。可传入 `tag="Unity"` 精确匹配单个标签，`folder="训练平台/通用模块"` 搜索指定目录及其子目录。folder 也可使用目录 ID 或“全局资源”，省略表示全部。引用按原资源 ID 去重，locations 按 itemId 返回原始 path 和 references 中的引用目录。旧服务端收到目录或标签筛选时返回 `library_folders_require_server_0.8.0`。
