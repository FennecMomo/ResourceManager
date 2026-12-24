# ResourceManager.Server 0.10.2

Windows 本机迁移工具包解压后运行 `Move-Server.cmd`，在服务器上选择非系统盘目录。工具会检查本机服务身份和空间，先正常停止指定实例，再切换程序和相对上传路径。勿直接剪切运行中的目录。

Windows 新安装将资源放在安装根目录的 `uploads` 中，旧安装升级后沿用原位置。请先核对安装盘和剩余空间，再按部署文档的“资源文件位置和迁移”操作。

配合 Windows 1.12.0 使用资源库回收站。只有发布者能删除、恢复或彻底删除原件。删除前需移除项目引用，回收站继续占用存储，彻底删除后无法恢复。

配合 Windows 客户端 1.11.0，资源库的 SkillsHub 可收录独立 Skill。上传包含非空 `SKILL.md` 的完整目录或单独的 `SKILL.md`，保留版本、编辑授权和项目引用。服务端只存储文件，不执行其中的脚本。

如要从旧服务器合并历史反馈，请按 `DEPLOYMENT.md` 的「迁移历史反馈」章节使用源码仓库的 `tools/import-feedback.py`。可先预览，支持不带附件的反馈。

Windows x64 首次安装请完整解压可信来源的签名 ZIP，运行 `Install.cmd`。安装后服务在后台运行，登录时自动启动。打开 [管理页](http://127.0.0.1:37646/admin/) 管理反馈、定时提醒和服务端更新。资源库、设备和文件在资源管理器客户端查看。

**直接运行 EXE 的便携版** 若使用默认数据目录，请保持旧服务运行，完整解压本包到新文件夹，双击 `Install.cmd`。安装器确认旧服务器身份后，在旧窗口按 Ctrl+C 正常退出旧服务，回安装窗口按回车继续。先前安装因 Move 访问被拒绝而失败时也可这样重试。自定义数据、上传目录、端口或启动任务请先按 `DEPLOYMENT.md` 核对配置。

**已安装的 Windows 版本** 从 0.7.0 或 0.7.1 升级时，在“服务端更新”选择 0.10.0 原始 ZIP。0.7.2 起可把新版签名 ZIP 作为文件发布到 Windows 客户端 1.6.4 及以上的“我的发布”公开分组，保持发布电脑在线。打开管理页的“服务端更新”就会检查局域网和更新目录，点击“检查更新”还可在没有本地新版时查询 GitHub。找到新版本后点“下载并校验”，确认“更新并重启”才会短暂断开连接。

配合 Windows 客户端 1.8.0，定时提醒可开启「稍后延时」。接收人可按管理员设置的分钟数稍后再看，任务详情显示再次提醒时间。资源库继续支持标签、项目子目录和全局资源引用。

独立的局域网反馈与公网工作空间服务端。保持 `feedback-v1` 兼容，`workspace-v1` 支持自动设备登记、在线名单、资源目录与分片中继；能力 `published-resources-v1` 对应客户端 0.6.2 起的本机发布，`stored-resources-v1` 对应客户端 0.6.4 的持久上传。客户端与服务端独立版本。

公网和 Linux 部署请参阅源码仓库的 [服务器部署说明](https://github.com/FennecMomo/ResourceManager/blob/codex/git-collaboration/docs/server-deployment.md)。Linux 包附带 `deploy/` 模板。公网仅通过 HTTPS 反向代理暴露 `/api/v1/workspace/*`，下文原有反馈接口仍按可信局域网使用。

## 启动

```powershell
.\ResourceManager.Server.exe --server-name "办公室反馈服务" --data-dir "D:\ResourceManagerServer"
```

默认端口：

- TCP `37644`：客户端直接提交、查询和关闭反馈。
- UDP `37645`：局域网自动发现。
- TCP `37646` 提供本机与局域网管理页。

在局域网电脑上打开 `http://服务器内网IP:37646/admin/`。在服务器本机也可访问 `http://127.0.0.1:37646/admin/`。能访问管理端口的内网设备无需登录，均可操作反馈、提醒、存储和服务端更新。用 `--admin-lan false` 可限制为仅本机访问。0.7.0 首次升级需在服务器本机的“服务端更新”页选择新版原始 ZIP。

可用参数：

```text
--data-dir PATH
--server-name NAME
--api-port PORT
--discovery-port PORT
--admin-port PORT
--admin-lan true|false
--version
--help
```

## 客户端发现与提交

客户端在反馈页点击“刷新”后，会优先检查本机 `127.0.0.1:37644`，再通过 UDP 广播发现局域网服务端。发现后服务端直接出现在投送目标下拉菜单第一项，不需要配对码或额外授权。首版只使用发现到的一台服务端，不处理多服务端选择。

## Issue 管理

管理页默认显示“处理中”的本地反馈和 GitHub Issue，可按来源、分类、状态以及标题或正文筛选。分类和状态使用独立色彩标识；本地反馈的待接受、接受、拒绝和完成按钮也采用不同的语义色。拒绝本地反馈时必须填写原因，拒绝原因会持久化；拒绝或完成后条目从默认处理列表归档，仍可切换到对应状态查看。

## GitHub 授权

GitHub 集成不使用共享 PAT、机器人 Token、Client Secret 或 GitHub App 私钥。需要先注册一个启用 Device Flow 的 GitHub App，只授予 `Metadata: read` 和 `Issues: read/write`，并把公开 Client ID 配置为环境变量：

```powershell
$env:ResourceManager_GitHubClientId = "Iv1.xxxxxxxxxxxxxxxx"
.\ResourceManager.Server.exe
```

维护者在管理页使用自己的 GitHub 账号完成设备授权，再填写一个已经安装该 GitHub App 的仓库。服务端每五分钟同步一次，也可以手动刷新。

客户端可以在运行环境使用同一环境变量，正式发布也可以在构建时传入
`-p:ResourceManagerGitHubClientId=...`；仓库发布工作流读取变量 `RESOURCE_MANAGER_GITHUB_CLIENT_ID`。
Client ID 是公开应用标识，不是写入密钥，也不会授予脱离用户账号的共享写入能力。

## 安全边界

首版按需求使用可信局域网 HTTP，不提供传输加密。任何能监听同一网络的人都可能看到反馈正文、附件或随机客户端标识，因此：

- 不要把 API 端口映射到公网。
- Windows 防火墙只向可信内网开放 TCP `37644`、UDP `37645` 和管理端口 TCP `37646`。
- 不要在不可信 Wi-Fi 上提交敏感资料。
- 日志不会记录反馈正文或附件内容。

附件使用白名单、数量和大小限制，服务端只保存并下载，不执行或解压附件。用户关闭反馈时只把状态标记为 `UserClosed`，不会物理删除后端记录。
客户端每分钟最多提交一条反馈，服务端全局每小时最多接收一百条。客户端随机标识不是授权凭据，只用于区分各自的状态查询和关闭操作；同一局域网内任何人都可以创建新反馈。

0.3.0 增加持久上传与离线下载、权限/删除、审计管理 API。包内 `DEPLOYMENT.md` 提供完整操作说明。默认不设上传配额或资源大小上限，反馈附件仍有独立限制。
