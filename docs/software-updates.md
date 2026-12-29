# 本机软件更新中心协议 v1

Windows 1.19.0 开发版在 **下载 → 软件更新** 中提供应用列表、当前与最新版本、检查时间和真实下载进度。沿用资源库已有的设备权限和版本文件，无需升级工作区服务端。需要运行支持此协议的资源管理器客户端。应用已经退出时不必启动主界面，安装方须先完成每个目录的登记。资源管理器退出期间不执行定时检查。

![软件更新中心](../ResourceManager.App/Assets/Help/13-02.png)

Windows 进程使用同一用户的命名管道 `FennecMomo.ResourceManager.Software.v1.<RM进程PID>`。优先使用环境变量 `RESOURCEMANAGER_CLIENT_PID` 指定的 PID，指定后不得扫描或回退到其他进程。平时可枚举当前会话的 ResourceManager 进程，用短超时连接。每次连接发一个 UTF-8 无 BOM 的单行 JSON 请求并读取一行响应。字段用 camelCase。使用异步双向管道。单次请求至多 32 KiB。

## 登记与查询

由应用主 EXE 自行登记。RM 按 Windows 提供的管道客户端 PID 核对可执行文件路径。调用方可以是安装器无窗口启动的同一 EXE。注册时不启动应用主界面。绑定使用服务器身份而非各电脑不同的绑定 ID。每个安装目录独立托管。请保留 RM 返回的 instanceId。

```json
{"protocol":1,"command":"register","appId":"BidDesk","exePath":"D:\\Apps\\BidDesk\\BidDesk.exe","displayName":"标书填报客户端","resourceName":"标书填报客户端","serverIdentity":"9c105a3683e84812bc6ced20dd762d80","itemId":"45e9494533974f66843b7aa688e963fe"}
```

已有安装重复登记为幂等操作，不会再创建检查器或替换用户已设置的策略。登记时由 RM 从该 EXE 文件版本读出四段实际版本。文件名规则为 `<appId>-A.B.C.D-win-x64.zip`。资源版本序号与应用版本分别处理。

```json
{"protocol":1,"command":"status","appId":"BidDesk","exePath":"D:\\Apps\\BidDesk\\BidDesk.exe"}
```

除 register 外可用 `instanceId` 替代 `appId` 和 `exePath`。同一入口支持 status、check、prepare、install、retry、setPolicy、cancelInstall、unregister。check 仅检查，prepare 下载并保留待安装状态，install 允许安装，retry 重试上次操作。自动托管登记后立即检查，随后约每 15 分钟检查一次，后台可自动下载并在应用关闭时安装。查询不产生写入。操作返回当前快照，进度由 status 轮询获取。

```json
{"success":true,"data":{"instanceId":"...","appId":"BidDesk","exePath":"D:\\Apps\\BidDesk\\BidDesk.exe","managed":true,"policy":"automatic","autoDownload":true,"autoInstall":true,"restartAfterInstall":false,"releaseNotes":"更新说明","state":"downloading","installedVersion":"0.14.0.0","latestVersion":"0.15.0.0","downloadedBytes":1000,"totalBytes":5000,"jobId":"...","updateId":"...","message":"正在下载","lastCheckedUtc":"2026-12-29T08:00:00Z"}}
```

没有值的版本、时间和任务号可为空。状态枚举为 idle、checking、current、available、queued、downloading、ready、waitingForExit、installing、installed、offline、failed、rolledBack。未登记返回 `{"success":false,"error":"not_registered"}`。其他错误也通过 error 返回。

## 策略与手动操作

- `setPolicy` 请求附 `policy`。选项为 `automatic`（下载并空闲安装）、`download`（下载后通知）、`notify`（仅提醒）、`paused`（暂停自动检查和安装）。首次 register 可传初始 policy，省略默认 automatic。已有实例只有 setPolicy 才能更改策略。autoDownload 对前两种为 true，autoInstall 只对 automatic 为 true。releaseNotes 取候选资源版本的 note。下载中的任务不因切换策略被删除。手动动作可覆盖当次策略。
- 每次启动应用可再次 register，返回这一个目录已有的快照，保留 ready 或 waitingForExit 和原 jobId。原有 pending.zip 保留在应用自己的目录，托管期间不要自行安装它。每个安装目录单独登记，不能共用实例号。RM 重新启动读取登记表并复核上次交接，不会因为软件没有启动而跳过。
- 发送 `{"protocol":1,"command":"check","instanceId":"..."}` 即可立即触发一次只检查。返回快照后轮询 status，检查时状态为 checking。重复点击进行中的操作只合并需求，不产生第二次下载。prepare 负责下载到 ready。应用内用户明确选择“立即更新”时发 install，可传 `restartAfterInstall=true`。返回 waitingForExit 后由应用提示保存，在全部窗口安全退出后才交接。安装器仅在该标记为 true 且安装成功时重开对应实例。用户取消关闭时可发送 `cancelInstall` 撤销本次手动重开与交接，保留已下载 ZIP。常规后台安装不重开。
- 同一实例中的手动退出重开意图仅用于这一次交接。其他安装实例和下一个后台版本不继承该意图。重复 register 如遇来源不一致，先核对来源，显式解除托管后再登记。

RM 调用成功且 managed 为 true 后，应用持久记录接管状态，关闭自己的周期检查及退出抢装。RM 暂时不在线不能触发另一套安装流程。应用自行处理保存稿件和最后窗口正常退出。RM 等待应用进程退出，不强制关闭。按实例串行并持久保存任务，同时由应用的安装锁做最终防重和竞态检查。

## 固定安装交接

RM 只调用登记过的本机主程序 `BidDesk.exe --rm-update "<request.json>"`，不通过 shell，不向用户显示主界面。应用在单实例转发、主窗口和自动检查之前识别此入口。请求文件由 RM 在专用临时目录写入，绝对路径如下，示例省略部分路径。请求中不提供可执行命令。普通探测由 RM 直接读 FileVersion，不要求另起探测进程。

```json
{"protocol":1,"action":"install","appId":"BidDesk","instanceId":"...","updateId":"...","exePath":"D:\\Apps\\BidDesk\\BidDesk.exe","installRoot":"D:\\Apps\\BidDesk","packagePath":"D:\\Cache\\BidDesk-0.15.0.0-win-x64.zip","targetVersion":"0.15.0.0","restartAfterInstall":false,"resultPath":"D:\\Cache\\result.json"}
```

应用验证 exePath、目录、包签名、目标版本及更新锁。可派生已信任的安装器后退出。请在结果路径同目录先写临时文件再原子改名，确保即使入口进程先退出，最终结果依然可读。RM 保留 ZIP 并等待结果文件，回读 EXE 的 FileVersion 核对目标。应用不删除 RM 包或工作目录，安装后默认保持关闭。

```json
{"protocol":1,"updateId":"...","state":"installed","installedVersion":"0.15.0.0","message":"安装完成"}
```

结果 state 仅用 installed、busy、failed、rolledBack。若安装前应用重新启动，返回 busy，RM 将回到 waitingForExit。安装失败或回退应写可读 message。无需向 RM 发送额外回调。

## 隔离联调

标书侧请提供支持上述协议的旧版目录和新版签名 ZIP，以及无界面登记命令 `BidDesk.exe --rm-register "<registration.json>"`。登记文件是上述 register JSON，exePath 取当前进程路径，并附 `resultPath` 字段。登记入口连接环境变量指定的临时 RM，将完整管道响应写入 resultPath 并退出。只使用临时实例和临时服务器，绝不硬编码办公室来源。测试时会向登记及交接进程传入相同的临时缓存根目录，子进程继承该环境变量。可将 BidDesk 更新缓存放在环境变量 `BIDDESK_UPDATE_ROOT` 指定的临时目录内。

在资源管理器仓库根目录先运行 `dotnet build tools/ServerChecks -c Release`。已构建后可重复使用下列入口。日志路径可选，指定时请使用已存在目录中的新文件。

```powershell
$env:RM_SOFTWARE_INTEROP_LOG = Join-Path $env:TEMP ("software-interop-" + [Guid]::NewGuid().ToString("N") + ".log")
dotnet run --project tools/ServerChecks -c Release --no-build -- --software-interop "<旧版目录或 BidDesk.exe>" "<新版签名 ZIP>"
```

仅传入受信任的、支持本协议的旧版本和可用签名包。测试会复制两个旧版目录，创建临时服务器和资源，以与旧版相同的版本号建立基线，确认登记进程退出且没有下载，再上传真实新版签名 ZIP。只推进隔离测试时钟 16 分钟，由正常调度器检查、下载和交接。读取结果文件与 EXE 实际版本，确认软件保持关闭、另一个目录和输入样件未改动。最后重新检查是否为最新版。独立的 `--software-checks` 覆盖等待退出、失败重试、策略和进程重启等状态，`--software-ui` 使用离屏界面检查交互。
