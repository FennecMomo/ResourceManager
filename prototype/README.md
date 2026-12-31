# RM Gallery 0.1.0 · Windows x64 离线原型

基线为 Windows 1.19.5（b6f2535）。独立 Rust / Win32 / GDI+ 程序，读取本机快照，不接入正式资料、更新、托盘、文件共享或服务器。双击 RM-Gallery.exe，旁边保留 sample 文件夹。左栏滚轮浏览目录，点击目录时包括子目录及全局引用。右侧可输入普通文本、滚轮翻页、拖动滚动条或点击卡片查看详情。未取样封面用分类占位。当前无拼音检索和写操作。

## 复测

从仓库根目录执行。需要 Windows x64、Rust 2024、匹配的链接工具、.NET 10、Python 3。GNU 工具链要能找到 dlltool 和 x86_64-w64-mingw32-gcc。更新快照时选择一个新的私有输出目录。快照含内部目录、发布者、版本等信息，只保存在被忽略的 dist 下，不上传。

```powershell
cargo build --locked --release --manifest-path prototype/Cargo.toml
dotnet build tools/ServerChecks -c Release
python prototype/snapshot.py <在线服务器绑定ID> dist/rust-demo/sample --covers 48
Copy-Item prototype/target/release/rm-gallery.exe dist/rust-demo/RM-Gallery.exe
python prototype/compare.py dist/rust-demo/sample
```

原型的 --check-window <快照目录> 创建隐藏窗口并验证搜索框输入及清空。--bench <快照目录> [输出文件] 不显示窗口，使用同一绘制函数，输出文件为 1260×820 BGRA 原始像素。输出 JSON 含命中 ID，仅用作本机比对。WPF 使用 ServerChecks --gallery-snapshot <快照目录>，临时资料、离线绑定、实际 MainWindow 和 LibraryArtwork.Decode，不创建桌面集成。

## 2026-12-31 对照记录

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
