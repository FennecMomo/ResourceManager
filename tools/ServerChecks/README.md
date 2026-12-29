# Invisible server connection checks

Run `dotnet run --project tools/ServerChecks/ServerChecks.csproj -c Release` from the repository root on Windows.

Uses fresh data below `dist/server-checks`, two ephemeral loopback servers, and an unshown WPF window. Checks independent tabs, roster push, reconnect after server restart, cached offline state, replaced session behavior, and safe shutdown. Writes offscreen layout images at 1260 and 1010 pixels; no desktop screenshot or input injection.

## Git 项目

只在隔离资料、未显示的 WPF 窗口和回环接口中运行。源代码默认使用系统 Git。验证 Windows 内置工具时使用下列构建开关，测试会清理子进程 PATH 并使用隔离用户目录。以下命令均在仓库根目录运行。

```powershell
dotnet run --project tools/ServerChecks -c Release -p:BundleWindowsGit=true -- --git-projects-bundled-only
dotnet run --project tools/ServerChecks -c Release -- --git-projects-scroll
dotnet run --project tools/ServerChecks -c Release -- --git-projects-organization
dotnet run --project tools/ServerChecks -c Release -p:BundleWindowsGit=true -- --git-projects-only
dotnet run --project tools/ServerChecks -c Release -p:BundleWindowsGit=true -- --git-projects-mcp-only
dotnet run --project tools/ServerChecks -c Release -p:BundleWindowsGit=true -- --git-projects-package-only dist/ResourceManager.Server-0.13.3-win-x64.zip dist/client-staging/ResourceManager.exe
```

最后一项在临时目录验签并运行服务端，用指定客户端的 `--mcp` 向隔离测试进程发出请求，检查真实 Git 和 LFS、重启、第二设备克隆与原有数据。可在最后另传先前签名包路径以验证旧库升级，先启动旧版写入测试资源、引用、网站和提醒，正常停服后替换临时目录的程序并核对身份和内容。实际用户资料、正在使用的客户端和办公室服务不参与。

0.6.2 adds publication target selection, synchronized resource trees/counts, selection/details at two window sizes, server update discovery, and persistence of offline publisher catalogs.

新增后台上传完成、服务器存储详情、服务器收藏身份/模式、持久任务进度、权限编辑器与独立版本显示检查，全程不显示窗口。

1.6.3 增加模拟局域网发现和公网连接检查，核对非默认端口、连接对话框地址、请求协议与身份不匹配处理。测试不连接真实的办公室服务器。

运行 `dotnet run --project tools/ServerChecks/ServerChecks.csproj -c Release -- --library-only` 单独验证资源库。使用隔离的客户端与服务器，覆盖多层目录、标签、全局引用、权限与版本、旧版兼容、AI 检索、重启持久化，并在 `dist/server-checks` 输出卡片和编辑页离屏预览。
