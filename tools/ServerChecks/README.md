# Invisible server connection checks

Run `dotnet run --project tools/ServerChecks/ServerChecks.csproj -c Release` from the repository root on Windows.

Uses fresh data below `dist/server-checks`, two ephemeral loopback servers, and an unshown WPF window. Checks independent tabs, roster push, reconnect after server restart, cached offline state, replaced session behavior, and safe shutdown. Writes offscreen layout images at 1260 and 1010 pixels; no desktop screenshot or input injection.

0.6.2 adds publication target selection, synchronized resource trees/counts, selection/details at two window sizes, server update discovery, and persistence of offline publisher catalogs.

新增后台上传完成、服务器存储详情、服务器收藏身份/模式、持久任务进度、权限编辑器与独立版本显示检查，全程不显示窗口。

1.6.3 增加模拟局域网发现和公网连接检查，核对非默认端口、连接对话框地址、请求协议与身份不匹配处理。测试不连接真实的办公室服务器。

运行 `dotnet run --project tools/ServerChecks/ServerChecks.csproj -c Release -- --library-only` 单独验证资源库。使用隔离的客户端与服务器，覆盖多层目录、标签、全局引用、权限与版本、旧版兼容、AI 检索、重启持久化，并在 `dist/server-checks` 输出卡片和编辑页离屏预览。
