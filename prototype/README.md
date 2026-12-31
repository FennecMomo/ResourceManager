# 资源管理器 Rust 0.15.8 · Windows 独立试用

基线为 WPF 1.19.5，分支为 `codex/rust-client-prototype`。实现使用 Rust、Win32、GDI+/WIC 及工作区协议。原有的十二个页面和 MCP 接口由同一份 Rust 业务代码提供。可写演示使用本机额外启动的 0.14.3 版 .NET 服务端。它不切换已安装的 Windows 客户端或其他正在运行的原型。

- [试用说明](TRIAL.md) 包含启动方式、示例仓库和实验数据目录。
- [本机验证与限制](VALIDATION.md) 区分隐藏窗口、协议互操作、性能测量和未做现场验收的内容。
- 默认独立窗口使用程序旁的 sample 快照和 runtime 资料。使用 --lab 可另外启动只监听本机的工作区、示例设备和测试客户端，资料在 lab 目录。试用版没有注册为正式资源管理器。
- release 构建启用 embedded-git 以携带 MinGit 和 LFS，需设置 RM_RUST_GIT_ARCHIVES 指向原工程锁定版本的工具归档。安装包文件名保留为 RM-Gallery.exe。第三方工具说明见 [Git 组件](../tools/embedded-git/NOTICE.md) 和 [差分工具](../tools/delta/README.md)。

## 从源码装配

在 Windows x64 工作树根目录执行。使用 Rust 2024、Windows GNU 链接工具、.NET 10 SDK、Python 3.11+。本机对照图生成还需要 Pillow。务必给出新的空目录，保留已有试用资料。下面示例假定已有本机快照（含 artwork 分类插图）且 Git 归档位于 .tools/windows-git。

```powershell
$env:RM_RUST_GIT_ARCHIVES = (Resolve-Path .tools/windows-git).Path
cargo build --release --locked --features embedded-git --manifest-path prototype/Cargo.toml
dotnet build tools/ServerChecks -c Release
dotnet publish ResourceManager.Server -c Release --self-contained false -p:BundleWindowsGit=false -o dist/port/host
python prototype/trial_package.py prototype/target/release/rm-gallery.exe dist/port/host dist/rust-classic/sample dist/rust-full --launcher
$env:RM_TRIAL_TEST_EXE = (Resolve-Path dist/rust-full/RM-Gallery.exe).Path
Remove-Item Env:RM_RUST_GIT_ARCHIVES
python prototype/test_client.py lab
python prototype/compare.py dist/rust-full/sample dist/port/final.json
python prototype/footprint.py dist/port/idle.json
```

运行 --check-window、--check-work、--check-lab 时不会显示客户端窗口。--check-work 只能由临时测试环境提供的资料启动。开启 RM_AUDIT_CONTROLS 的面板验证覆盖悬停、按下、取消与禁用状态。工作区和临时应用检查的准备方式见后续版本记录。完整离屏截图生成后，可用 review.py 将 dist/port 下的 WPF 参考图、Rust 原始帧和统计 JSON 编成离线对照页。快照与界面图含内部资料，只放在忽略的 dist 目录，不入库。

## 开发记录

<details>
<summary>0.1 至 0.5 的快照原型与早期复测方式（历史记录）</summary>

### RM Gallery 0.5.0 · 独立 Windows 原型

基线 Windows 1.19.5（b6f2535）。Rust 原型与现有客户端各用自己的进程、端口、资料和启动入口，不读取正式客户端的凭据。程序文件放在 dist/rust-classic，目录内的 sample、runtime 和页面图不进 Git。启动 RM-Gallery.exe，无需安装，关闭窗口保留后台，在任意页面右下角点击“退出原型及后台”完全退出。后台运行的是同一 EXE 的 --core 模式，不会注册系统服务、开机启动或抢占正式版管道。

- 资源库使用离线只读快照，支持目录、引用、标签和拼音搜索。可滚动、拖动滚动条和点击卡片查看详情。有采样的封面优先用快照，没有封面的资源复用原客户端的分类插图。Ctrl+F 定位搜索，方向键可切换资源，Escape 收起筛选。刷新仅重新读取本地目录。
- 设备页点“刷新”按 ResourceManager.LanDiscovery.v1 查询局域网，点设备读取其可访问的单文件。未借用已安装设备的授权，正式版可能拒绝匿名请求。在“我的发布”中打开共享文件夹放入一个普通文件。在设备页上方选择“本机共享”，选中文件后点“下载资源”即可走完整 HTTP 接收路径。
- 下载页显示活动任务、实际字节和当前后台会话的最近 50 条结果。一次接收一个文件，临时文件完成后通过同盘硬链接发布，使用 NTFS，拒绝覆盖。SHA-256 是接收端计算的摘要。无目录打包、断点续传或跨后台重启的任务恢复。
- 服务器页通过工作区 capabilities 和 health/ready 对照固定服务 ID 与公钥。连接成功后后台每分钟复查一次，无需窗口打开。不执行加入工作区、上传或写操作，不同步实时资源目录。当前只支持局域网和本机 IPv4 HTTP。

### 运行目录及范围

runtime/settings.json 的 server 对象包含 address（IPv4:端口）、id 和 publicKey，取自已知服务器。缺省不配置远端。默认 HTTP 和 UDP 应答仅监听回环随机端口。外部发现请求仅在点击时发送。如需让另一台 Rust 原型取文件，在提供方的独立配置顶层设置 shareWith 为指定对端内网 IPv4，重启原型后台后监听临时 HTTP 端口和 UDP 38643，仅允许本机和所选 IP 读取 shared 顶层普通文件。不要放私密资料。不会修改防火墙。可通过 targets 数组指定发现地址（IPv4:UDP端口），udp 指定原型应答端口，勿占用正式版 37643。控制通道仅在回环，control.json 属于运行时数据，不可分享。

## 复测

从仓库根目录执行。需要 Windows x64、Rust 2024、匹配的链接工具、.NET 10、Python 3。GNU 工具链要能找到 dlltool 和 x86_64-w64-mingw32-gcc。更新快照时选择一个新的私有输出目录。快照含内部目录、发布者、版本等信息，只保存在被忽略的 dist 下，不上传。

```powershell
cargo build --locked --release --manifest-path prototype/Cargo.toml
dotnet build tools/ServerChecks -c Release
python prototype/snapshot.py <在线服务器绑定ID> dist/rust-classic/sample --covers 48
dotnet tools/ServerChecks/bin/Release/net10.0-windows/ResourceManager.ServerChecks.dll --gallery-reference dist/rust-classic/sample dist/rust-classic/review/wpf
Copy-Item -LiteralPath dist/rust-classic/review/wpf/artwork -Destination dist/rust-classic/sample/artwork -Recurse
Copy-Item prototype/target/release/rm-gallery.exe dist/rust-classic/RM-Gallery.exe
python prototype/compare.py dist/rust-classic/sample
python prototype/check_core.py prototype/target/release/rm-gallery.exe dist/rust-classic/sample
```

原型的 --check-window <快照目录> 创建隐藏窗口并验证搜索框输入及清空。--bench <快照目录> [输出文件] 不显示窗口，使用同一绘制函数，输出文件为 1260×820 BGRA 原始像素。输出 JSON 含命中 ID，仅用作本机比对。WPF 使用 ServerChecks --gallery-snapshot <快照目录>，临时资料、离线绑定、实际 MainWindow 和 LibraryArtwork.Decode，不创建桌面集成。

## 0.1.0 · 2026-12-31 对照记录

同一台 Windows 电脑，真实目录快照 322 项、33 个目录、273 处引用，取列表前 48 张可用封面。两边都从本地文件一次性加载全部样本封面，目标 320×200。交替次序运行五轮，每轮各开新进程，按进程结果取中位数。搜索「机器人」「视觉」「模型」各三次并分别清空，共 18 个样本，按耗时排序取中间偏高一个。每个词的命中 ID 集合逐一相同（144、241、276 项）。滚动每次 230 像素，共 15 次取中位数。

| 指标 | WPF 1.19.5 | Rust 0.1.0 |
|---|---:|---:|
| 读取 JSON 和构造索引 ms | 63.17 | 6.35 |
| 载入 48 张本地封面 ms | 136.42 | 340.31 |
| 读目录至首次离屏画面完成，含上述操作 ms | 790.06 | 369.75 |
| 搜索或清空至离屏重绘 ms | 104.51 | 14.33 |
| 滚动一步至离屏重绘 ms | 40.96 | 13.92 |
| 操作后进程工作集 MiB | 319.23 | 27.20 |
| 操作后私有提交 MiB | 264.05 | 19.19 |

WPF 创建完整窗口，RenderTargetBitmap 反复绘制整个界面。Rust 仅实现资源库，用 Win32 位图绘制可见卡片，搜索框在离屏测试采用文字模拟。两边的模板、渲染路径、缩略图处理、索引结构不同。WPF 封面计时包括向现有卡片绑定图片，Rust 包括高质量双三次缩放、填充和转换 HBITMAP。Rust 预先加载样本封面耗时占首幅画面约 92%，后续优先测按需加载。数据不能用于推断纯语言差距、实际帧率、完整客户端常驻内存或冷启动。测试不含网络、输入防抖、系统启动进程和创建窗口，未测试长期运行。

## 升级兼容性

现有 1.19.5 通过 MainWindow.ServerUpdates.cs 校验 PE 架构和版本，ClientUpdate.cs 启动下载的程序并等待 --apply-update 交接。正式切换需提供匹配的 x64 EXE、产品名、版本资源与摘要，支持更新交接、旧进程退出、备份替换、--update-start 启动信号及失败恢复，保留 --background、--mcp、本机单实例和用户资料。跨技术栈优先全量包。只合并 Git 分支不会发布更新。此原型不实现更新协议，禁止投放更新源。

## 0.2.0 · 异步封面与拼音

同一快照重新交替测五轮。Rust 先绘制文字和占位（11.76 ms），首个可见范围 11 张图就绪并重绘共 65.09 ms，工作集 21.70 MiB，搜索重绘 7.62 ms。滚动含等待可见图为 20.94 ms，WPF 已预载 48 张时为 20.39 ms。两者接近。WPF 本轮含 48 张首次绘制 355.74 ms，搜索重绘 44.60 ms，工作集 308.43 MiB。Rust 单独串行解码 48 张仍需 191.96 ms，WPF 82.03 ms。不同于 0.1.0，Rust 指标 first 不含封面，visible 包含可见图片等待，decode 为单独测试。离屏等待使用 2 ms 轮询，窗口使用 25 ms 定时器。均不代表实际桌面帧率。

三个后台线程仅领取当前可见请求，缓存上限为可见槽位加 12。首次拉丁字母搜索时按需构建拼音索引，支持全拼、首字母和中英文混输，使用单字默认读音，未做多音词消歧。已验证 jiqiren、jqr、ji器ren、机qr 覆盖本次“机器人”结果，允许同音扩展。

## 0.3.0 · 连接与后台验证

check_core.py 用临时目录和回环端口，双核心进行 UDP 发现和 HTTP 传输。覆盖 16 MiB 逐字节与摘要核对、接收期间断开控制连接、冲突不覆盖、截断清理、服务器公钥不符、重复启动、关闭后台。提供快照参数时还会使用隐藏窗口走真实页面操作，启动独立核心、读取测试服务器、下载本机示例、关闭重开并核对核心 PID。实机另对办公室 0.14.3 做只读检查、对本机现用客户端做回环发现。未测试跨物理电脑传输、正式登录、托盘、真实高 DPI 交互或长时间稳定性。

## 0.4.0 · 浅色工作区

沿用正式客户端图标、224 像素侧栏、浅色渐变与蓝色选中标记。四个主入口纵向排列，资源目录放在导航下方，目录和内容均可拖动滚动。搜索右侧可以切换网格和列表，切换时保留目录、筛选和选择。传输中显示进度，任务结束后仅留一条结果，接收记录仍保留摘要。

0.4 原型与仍在使用的 0.3 原型分目录，首次试用不要复制旧目录下的 control.json、core.lock 或设备 ID。四页预览来自隐藏窗口调用的实际绘制函数，原生搜索控件在离屏输出中使用相同位置的文本代替。


## 0.5.0 · 原版界面及交互对照

- 基于正式版 MainWindow.xaml、Surfaces.xaml、LibraryTilePanel 和 MainWindow.Motion，按 1260 × 820 的 WPF 离屏结果检查结构。左侧工作空间宽 224，目录默认宽 232，可拖动。默认尺寸下资源卡片区域为 470 × 530，右侧常驻详情为 282 × 530。宽度改变时优先保留目录和详情的可用尺寸。
- 恢复目录折叠、横纵滚动、可输入的分类及标签筛选、我的资源、SkillsHub、引用跳转、标签按钮和版本选择。保留 0.4 的列表模式。发布者映射来自本地快照的 display.json，未提供身份时禁用“我的资源”。版本记录是快照信息，无法下载原件或写入工作区。
- 设备、我的发布、资源库、下载、服务器已接入原型功能。我的发布仅查看独立共享目录。其他页面及正式写操作保留位置并置灰，底部提示范围。版本卡不检查正式更新。窗口关闭不停止共享，使用右下角独立退出按钮结束后台。
- 切页 180 ms、快速切页不重播，按钮和选中反馈 235 ms。按系统动画及高对比度设置关闭动效。滚轮按 0.68 缩放，逐帧移动剩余距离的 24%；Shift+滚轮横向浏览长目录。隐藏窗口验证实际绘制的普通、悬停、按下、取消、选中及禁用状态，稳态画面按控件区域比对。
- --gallery-reference 导出原 WPF 四页、布局坐标和八类正式插图，输出须为新目录。复测 Rust 画面可将 RM_PREVIEW_DIR 设为已建的临时目录后运行 --check-window；page0 至 page3 的原始像素用 1260 × 820、BGRX 解读。compare-ui.html 的左侧使用 wpf/{library,devices,servers,downloads}.png 或 v04/page0.png 至 page3.png，右侧使用 rust/page0.png 至 page3.png。部署时将模板作为同级 index.html。图像内可能含设备和网络信息，不入库。
- 复验用 322 项、33 目录、273 处引用、48 张真实封面。五轮中位数：Rust 首次文字卡片 29.25 ms，可见区六张图就绪 69.69 ms，搜索 11.51 ms，滚动等图 21.22 ms，工作集 27.87 MiB；WPF 预载 48 张后首次绘制 417.06 ms，搜索 50.37 ms，滚动 21.60 ms，工作集 309.19 MiB。Rust 单独串行解码 48 张为 201.22 ms，WPF 为 86.97 ms。口径与功能范围不同，不推算整机帧率或正式版占用。
- 另验 1010 × 670、1600 × 940 及 100%、125%、150%、200% 离屏绘制和命中区域，双端回环传输 16 MiB、同名保护、截断清理、离开并重开界面复用核心。可见桌面的多显示器切换、输入法候选、实际拖动手感和跨物理设备传输仍待验收。

</details>

## 0.6.0 · 完整迁移的服务层检查点

仅限独立工作树。保留 0.5 快照入口作为对照。原型的本机控制和数据都限定在单独的 runtime 中，密钥按 Windows 用户保护。新增 Rust 原生签名设备协议、工作区会话、发布和分组权限、目录传输、分块续传、工作区中继、收藏、提醒和备忘录存储、帮助、设置及校验后切换资料目录。启动时不登记正式 MCP 或开机项，不覆盖其他程序实例。--mcp [资料目录] 的 173 项定义取自原版；工具定义和业务迁移分别验收。这个提交不作为已完成的桌面版交付。

在仓库根目录构建 tools/ServerChecks 后，运行 python prototype/test_client.py stdio base peers files storage resume local。测试生成独立身份和目录、原版 C# 回环对端及 0.14.3 回环服务器，覆盖双向握手、文件夹、空文件、同名保护、指定设备可见性、上传暂停、下载重启续传、资料迁移。SHA-256 与实际文件对照。帮助文本与工具定义通过 python prototype/export_contract.py tools/ServerChecks/bin/Release/net10.0-windows/ResourceManager.exe 从未连接客户端的工具目录导出。

## 0.7.0 · 资源库、网站和 Git 服务层

原生 Rust 实现工作区资源、可见性、协作、回收站、版本下载、自动封面、站点登记与托管包替换、Git / LFS 和个人/团队分类。用 0.14.3 临时服务器和两个独立用户执行 python prototype/test_client.py library sites projects，覆盖版本冲突、实际下载、站点访问及换包、权限与备注、脏工作区拒绝拉取、快进和大文件字节核对。此检查点仍在接入桌面。

构建单文件内置 Git 版本前将 RM_RUST_GIT_ARCHIVES 指向已下载的固定版本 MinGit 和 Git LFS ZIP 所在目录，执行 cargo build --release --locked --manifest-path prototype/Cargo.toml --features embedded-git。运行时校验两份官方归档的固定 SHA-256 并按独立资料目录展开，只在子进程环境传递 Git 凭据。开发构建未内嵌时也可从指定目录读取，未提供则使用系统 Git。

## 0.8.0 · 聊天、AI、反馈与网关兼容

原版和 Rust 试用端双向校验文字和私发图片。私发按签名接收者隔离；文件预览、消息读回、重试、撤销、已读和下载进度在独立资料中记录。AI 查找以每个请求设备的具体文件夹为范围，CLI 只接收 JSON 元数据及有限的文本摘录。测试用临时模拟分类器，不调用真实账号。反馈测试仅连接临时工作区。默认不开启 LAN 接入、路由器映射或系统自启。仅在明确保存试用设置后更改独立资料。真实 GitHub 设备登录、WAN、UPnP 映射和 Codex 额度不在自动测试中。网关刷新限已配置入口、已有端点和设备快照中返回的映射。

运行 python prototype/test_client.py text_and_chat ai_scope feedback router。ai_scope 需要 rustc，仅在临时目录下编译 fixture_classifier.rs，随测试目录清理。

## 0.9.1 · 托管软件和试用客户端更新

- --core 与 --background 使用本机当前用户的 Software.v1、Control.v1、Ai.v1 管道。软件登记只接受由 Windows 核实的调用方 EXE，按应用和目录区分，安装只调用登记程序的 --rm-update，等待结果后再从磁盘读取版本。支持自动、下载、通知、暂停，应用已打开时等待其自行保存和退出。
- 工具定义从原版导出；--mcp [独立 runtime 目录] 默认仅连接程序旁的 runtime。自动同步限定在独立资料目录下的 skills，保留自定义内容。没有改写正式 MCP 或 Skill。
- GNU 构建需 as.exe。PE 的产品名、版本和原图标由 windows_resources.rs 生成。--apply-update / --update-start 仅允许替换带独立资料和快照的 RM-Gallery.exe；程序版本、校验值、来源和父进程会在切换前核对。不会接管正式 ResourceManager.exe。首次 C# 生产迁移仍需正式发布授权和数据兼容验证。
- tools/TrialUpdateFixture 测试替身仅可在临时目录执行。用 dotnet build tools/TrialUpdateFixture -c Release -p:Version=0.6.1 -p:FileVersion=0.6.1.0 -o dist/port/trial1，再用 0.6.2 / 0.6.2.0 生成 dist/port/trial2，执行 python prototype/test_client.py software。另存已验证的 0.9.0 隔离包到 dist/port/trial-old.exe 后执行 python prototype/test_client.py compatibility upgrade。覆盖 173 工具清单、真实 stdio、两个独立安装目录、软件关闭升级、等待退出、取消并复用已下载包、可信来源、安装交接和启动失败回退。真实生产应用未被启动或更新。

## 0.10.0 · 原生窗口接入

- 左侧保持正式版 12 个页面的名称、次序、图标和组件层级。已连接的资源库支持实际操作，旧快照可单独切回。项目一栏支持团队及个人整理、成员、本地关联、文件选择和提交历史。
- 设置、反馈、共享、收藏、传输、聊天、网站、AI 请求、软件托管、工具箱、帮助及更新历程使用独立后台。草稿和登记不写正式版资料。
- 在完成 ServerChecks 和 Rust 的 Release 构建后运行 `python prototype/test_client.py desktop`。在临时目录启动专用工作区和两个设备，实际触发隐藏窗口布局和控件，核对 Git 远端提交、聊天和文件、资源回收恢复及反馈等。自动运行需构建内置 Git，或者提供对应的 RM_RUST_GIT_ARCHIVES。
- `--check-window` 单独验证快照，`--check-core` 回归早期传输。窗口测试不发送桌面输入，不触发正式更新、办公服务器写入或 GitHub 授权。0.10 是窗口接入节点，尚未覆盖托盘与独立的桌面提示窗。

## 0.11.0 · 常驻与桌面提示

- 只有用户实际打开试用窗口，或该独立目录启用桌面功能后正常自启，才创建本目录的托盘图标。关闭窗口遵循“关闭窗口后继续在系统托盘共享”，菜单可返回主窗口、检查更新或退出并停止共享。新消息计数包含静音会话，仅未静音的消息闪烁。
- 提醒和备忘条由后台进程管理。支持临近截止变色、拖动位置、透明度、锁定、解除置顶和到期确认。关闭时检查未保存设置并等待反馈草稿写完。
- `python prototype/test_client.py desktop` 使用隐藏的真实 Windows 弹窗检查状态和保存结果。覆盖最多同时两条、备忘位置与锁定、取消置顶保留记录、稍后提醒、过期回执、临时静音和未读计数。未在用户桌面显示真实托盘、操作 Explorer 或登记开机启动。

## 0.12.0 · 软件更新中心

下载页内按安装目录列出软件，右侧显示选中实例的版本、进度、说明与策略。支持全部检查、仅下载、等待退出、取消本次安装和重试。通过 `python prototype/test_client.py software` 用两个临时程序核对版本隔离、策略更改和进度，检查安装完成后的文件版本和字节。

## 0.12.1 · 下载进度与队列

- 桌面下载留在当前页面。进度环显示最早开始的任务，侧栏按所有活动任务总字节聚合，点击浮窗进入下载页并定位。与原版相同，最多同时下载两项，后续任务按进入队列的顺序开始。完成后统计资源下载，暂停、恢复和删除继续按任务 ID 处理。
- `python prototype/test_client.py queue` 在临时本机工作区用受控延迟验证并发与排队。中止一个等待 library_fetch 的测试 MCP 时，仅撤销该调用方尚未开始的下载，桌面任务继续，三个同名输出分别校验。与 desktop、resume、library、software 的组合检查通过。

## 0.13.0 · 文件选择、发布与私发

- 在“我的发布”和“上传”中恢复文件与文件夹菜单、Windows 原生多选对话框和拖放。分享时可选择引用或副本。备注在发布详情里直接编辑，接收设备可多选，按对方能力选择持久卡片或一次性提醒。
- 批量发布、私发和上传逐项处理并返回失败清单。复制时支持取消并报告字节数，保留已经完成的项目。更换引用或撤销副本只清理该记录的托管副本，保留原文件。
- `python prototype/test_client.py batches desktop` 在新建目录覆盖两个收件设备、同一批多个文件与目录、去重、失败及取消后的资料保留、分享方式切换、备注和发布目标勾选。隐藏窗口通过对话框返回值继续测试，未在真实桌面打开系统文件选择器。

## 0.13.1 · 资源库二级页面

- 对齐原版顶部返回与保存、两栏编辑、授权人员列表、批量处理申请和回收站。可在一个版本中同时修改资料与文件。进入“引用全局资源”后可在网格或列表内查看候选项，排除已引用资源。
- 可预览本地图片、自动生成或统一项目封面。按资源编号保留已解码的封面，修订号变化后刷新图片。授权、撤销以及立即重开编辑窗口时保留原封面。
- `python prototype/test_client.py desktop library` 已验证角色、引用去重、成员与编辑授权撤销、文件与资料联合提交、另一个设备下载 v1/v2 并逐字节比较、批量审批、回收恢复、版本冲突、更新忽略及独立 Skill 入口。

## 0.14.0 · Git 工程交互

- 右侧直接编辑项目，预览本机显示名与目录。支持仅创建服务器仓库、关联已有 Git 仓库、在本机工程初始化 Git。创建前检查路径、分支与重复关联，创建后关联失败会保留远端结果。
- 克隆与网络同步支持取消，使用独立 Windows 作业对象约束子进程；本地提交和合并不强制中断。验证 `python prototype/test_client.py project_modes desktop projects git_cancel`，包括借助本机临时服务端阻塞仅此次克隆，确认取消后无临时副本且服务器项目仍可读取。

## 0.14.1 · 资源分组树与设备移除

- 本机发布、直连设备和服务器资源恢复分组树，复用原版 ResourceTreeNode 的文件/目录轮廓和颜色。子目录按展开加载。直连显示资源状态和备注，服务器资源支持收藏与上传权限。按项目 ID 保持选择，切换和折叠时清除无效项。
- 移除设备以单个本机资料事务清理白名单、收藏、提醒、备注及 AI 授权。默认保留聊天并取消未送达消息，用户明确选中后才清除聊天及该设备的托管副本。
- 已通过 `python prototype/test_client.py desktop removal peers files storage`。包括三级分组、超长中文文件名双向滚动、关闭子树、服务器权限面板、第三台设备授权保留、原版测试设备互通及中继文件内容。

## 0.14.2 · 网站管理

网站按窗口宽度自动排为 1 至 5 列，原位切换管理或发布页面。可填写本机地址、登记网址、部署运行包或保留现有包仅更新资料。未知发布者留空，管理入口按登记身份显示。通过 `python prototype/test_client.py desktop sites` 验证链接信息、另一设备无管理权、站点 ZIP 部署与替换、实际 HTTP 内容及撤下。

## 0.15.0 · 可写的本机联调

`--lab` 在独立 lab 目录启动同一仓库的 0.14.3 服务端及另一份独立 Rust 核心，API、网站与管理接口绑定回环。首次生成 6 个资源、一个含初始化提交的 Git 工程、一个静态托管网站和示例对话。示例仓库的首次提交及推送仅指向新建的本机地址。空仓库克隆后若未取得 HEAD，使用服务端默认分支。常规客户端的离线快照仍可切换。只有完全退出这份试用后台才会停止其服务和示例设备。

使用 `dotnet publish ResourceManager.Server -c Release --self-contained false -p:BundleWindowsGit=false -o dist/port/host` 准备配套服务，Rust 内置 Git 的运行目录会传入子进程。运行 `python prototype/test_client.py lab` 在临时新目录装配和验证两次启动、资源和项目身份、下载、HTTP、示例设备及子进程退出。打包边界见 `trial_package.py`，操作说明见 [TRIAL.md](TRIAL.md)。

## 0.15.1 · 文件入口和连接偏好

支持独立 EXE 的 `--explorer-publish <完整路径>` 与 `--explorer-send <完整路径>`，只排队打开确认面板，不修改现有 Explorer 关联。连接偏好关闭时启动不重新加入已保存的服务器。开启时优先使用已有绑定。验证 `python prototype/test_client.py preferences desktop lab`，覆盖重开、原身份恢复、两个独立文件请求的排队与取消以及配套服务的起停。

## 0.15.2 · 控件与可比较的界面测量

- 支持 Tab/Shift+Tab、列表键盘选择、Ctrl+F、F5 及取消。改正已选行、勾选框、目录箭头等的悬停和按下反馈。后台界面请求附带修订标记，未变化时免传完整列表，按宽度和 DPI 缓存更新历程排版。
- 设 `RM_AUDIT_CONTROLS=1` 运行 `python prototype/test_client.py desktop software`。按控件与启用状态去重，在运行的隐藏窗口中核对默认、悬停、按下、移出取消及恢复后的像素。两条流程合计 303 次检查，其中 27 次为禁用状态。输入法候选、原生文件选择器和系统托盘未在用户桌面接管实测。
- 对照脚本现在先核对首屏六个资源 ID 与三次搜索的完整 ID 集合。两端同尺寸、先绘制文字卡片，再绘制首屏六图，单独记录 48 张串行解码和 12 页切换。可选第二个参数写本地统计 JSON，设置 RM_TRIAL_TEST_EXE 使用装配后的 Windows 程序。

## 0.15.3 · 按显示尺寸解码封面

使用 Windows Imaging Component 在当前工作线程将图片缩放到 320 × 200 后直接写入位图，保留原 GDI+ 解码回退。首屏与滚动仍按可见区加载。使用同一份 322 项快照交替测量五轮。48 张封面逐张解码中位数由 190.86 ms 降至 76.34 ms，滚动由 20.77 ms 降至 14.28 ms；界面进程工作集 31.04 → 32.97 MiB。独立 UI 测量未包含后台、Git 子进程与本机联调服务端。

## 0.15.4 · 连接诊断和可达性应答

- 服务器页恢复可编辑的目标地址、六项诊断与复制结果。仅检测给定工作区，诊断不会加入服务器或更换绑定。已复测本机未登记、已登记及不可达端口。
- 客户端开启局域网共享与自动连接、服务端支持相关协议时才上报监听端口。仅响应来自已登记工作区的有效可达性请求，重查固定的服务能力与健康地址，沿用原版身份和时间范围。没有新增防火墙规则或真实网络探测作业。
- 建好 tools/ServerChecks 后运行 `cargo test --release --manifest-path prototype/Cargo.toml observer_interoperability`，用临时身份和 .NET 原版协议检查应答、错误来源、重复请求与设置条件。未在真实办公网络触发恢复。

## 0.15.5 · 试用通道与交付检查

- 独立更新只列出比当前版本高的 Rust 候选，屏蔽其他 Windows 程序和正式 WPF 发布包，安装前再核对产品名、版本、来源、大小和校验值。查询状态不会等待更新操作释放锁。仅用户从已打开试用窗口安装时才请求重开窗口。
- 通过 `python prototype/test_client.py channel upgrade compatibility`。本次用 `RM_TRIAL_PRIOR_EXE` 指向临时 0.15.4 可执行文件。0.15.5 成品验证了正常交接、完整还原旧程序、原本机身份、173 个 stdio 工具名称与两份内置 Skill。未将试用包放入团队或公开更新源。

## 0.15.6 · 聊天操作与原生输入

- 恢复文字按段选择、右键复制和全选。原生输入框随内容增高至五行，输入法编辑与换行保留。纠正多行输入区内边距挤掉实际 EDIT 控件的情况。
- 拖入和粘贴的纯图片自动按副本发送，准备期间切换收件人会取消。粘贴支持位图和文件列表，混合文件仍可选分享方式。TIFF 使用 Windows 解码器。选择复制时读取原图，保留另存为、下载、打开本机资源、撤销私发和清理残留。
- 撤销和清空聊天用事务同步消息与访问权限，随后清理对应托管副本，保留原文件、其他会话和已经下载的内容。
- 检查命令为 `python prototype/test_client.py desktop text_and_chat removal`。隐藏窗口读取真实 EDIT 控件，验证了局部复制、中文及表情换行、自动增高、发送后清空、三端切换和附件字节。测试位图直接提供给程序，未访问用户的系统剪贴板。桌面上的输入法、右键原生菜单和外部拖放仍待实机验收。

## 0.15.7 · 反馈详情与设置

- 反馈详情可打开已有的远端链接，没有链接时禁用。帮助页保留整段接入指令复制操作。
- 存储迁移后显示查看旧位置的提醒，确认后只打开目录。入口保存后刷新，修改已有地址时沿用其编号。回环测试只访问已配对的端口。
- 隐藏窗口 `desktop` 和 `router` 用例验证了外部操作路由、确认和取消、测试文件保留、两台回环设备的新增和改名刷新。未实际启动浏览器、文件管理器或操作路由器。

## 0.15.8 · 试用版客户端更新与成品复验

- 前台安装保留原版四步窗口，支持失败时重试、打开或恢复旧版、复制日志路径。仅显式的前台安装才启动窗口。后台更新在新版退出且未确认启动时自动恢复旧程序。程序仍被占用时保留备份和日志。日志在试用目录的 `runtime/client-update.log`，结果在 `runtime/last-update.json`。
- 来源选择器明确区分本地快照与已连接工作区。本机联调不提供客户端自身的安装操作。打包脚本可通过 `--launcher` 在包内创建“本机联调”快捷方式，不创建桌面项目或注册自启。
- 通过 `desktop`、`software`、`lab`、`queue`、`upgrade`、`channel`、`compatibility`、`text_and_chat`、`sites`、`feedback`、`preferences` 和窗口、后台检查。成品在 0.15.7 的独立临时副本上验证成功更新、失败还原和四步日志。恢复和重试按钮另以隐藏窗口检查状态和命中。未在桌面手动操作更新弹窗。
- 将 `RM_TRIAL_SIGNED_SITE` 指向已有的签名 WorkshopSite 运行包后执行 `python prototype/test_client.py sites`，可在临时回环服务验证后端读写、同址替换、数据保留和撤下。未指定时只运行静态站点和链接测试。
