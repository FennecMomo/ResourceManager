"""Encode unmodified hidden-window frame buffers into a local comparison folder.
Requires Pillow. No client names, identifiers, user content, or screenshots go to Git.
Run after the desktop, lab, software, queue, window checks and the matched benchmark.
"""
import argparse
import json
import shutil
import tomllib
from pathlib import Path
from PIL import Image
ROOT=Path(__file__).resolve().parent
PAGES=[
    ('设备','devices','live-devices'),('我的发布','publish','live-published'),
    ('资源库','library','live-snapshot'),('网站','sites','live-lab-site'),
    ('聊天','chat','live-lab-chat'),('收藏','favorites','live-checked'),
    ('下载','downloads','live-queue'),('反馈','feedback','live-feedback'),
    ('设置','settings','live-settings'),('工具箱','toolbox','live-toolbox'),
    ('服务器','servers','live-servers'),('更新历程','history','live-history')
]
SCENES=[
    ('本机联调 · 可编辑的资源库','live-lab','六个本机示例，分别来自联调客户端和示例设备。'),
    ('资源库 · 列表视图','list','同一份离线快照，切换成紧凑列表。'),
    ('资源库 · 选择版本','versions','查看历史版本、作者及备注。'),
    ('资源库 · 新建与封面预览','live-publish','自动生成封面后，预览与名称和版本资料同时显示。'),
    ('资源库 · 编辑与授权','live-editor','原上传设备可以向在线成员授权。'),
    ('资源库 · 提交 v2','live-commit','文件、简介、标签与版本说明一次提交，旧版本仍可下载。'),
    ('资源库 · 引用全局资源','live-reference','按目录排除已经存在的引用。'),
    ('资源库 · 项目成员','live-folder-grant','在所属项目管理目录的协作成员。'),
    ('资源库 · 批量审批','live-requests','待处理、我提交的、已处理三个视图。'),
    ('资源库 · 回收站','live-trash','还原前核对所属目录，彻底删除需要确认。'),
    ('Git · 项目列表','live-lab-projects','按项目目录组织仓库，可通过编号申请加入。'),
    ('Git · 创建项目','live-git-create','创建时可指定团队备注、个人备注和本机工程模式。'),
    ('Git · 项目整理','live-organize','本机优先使用个人备注，其他成员读到团队备注。'),
    ('Git · 关联已有工程或初始化','live-git-initialize','工程目录属于本次联调，未接管日常项目。'),
    ('Git · 勾选文件','live-git-local','仅提交勾选的文件。'),
    ('Git · 初始工作目录','live-lab-changes','示例仓库留有一份待提交的 CSV。'),
    ('Git · 服务器记录','live-lab-history','已读取本机服务端仓库的初始提交。'),
    ('我的发布 · 分享方式','live-publication','引用原位置或保存独立副本。'),
    ('我的发布 · 目录展开','live-expanded','展开后按需读取，支持长文件名横向滚动。'),
    ('我的发布 · 编辑备注','live-file','备注、移动、权限、发送和撤销。'),
    ('我的发布 · 访问范围','live-permissions','可按设备选择访问权限。'),
    ('设备 · 服务器存储','live-stored','按设备查看服务器保存的文件，资源所有者可管理权限。'),
    ('服务器 · 连接诊断','live-diagnose','本机回环连接不依赖局域网发现，诊断保留当前绑定。'),
    ('网站 · 管理已有链接','live-website-edit','外部网址管理不会自动添加登记设备为发布者。'),
    ('网站 · 托管 ZIP','live-website-create','测试中使用两个真实 ZIP 版本核对 HTTP 内容。'),
    ('升级 · 安装步骤','desktop-install','独立安装进程的四步进度。这里是隐藏窗口的界面状态检查。'),
    ('升级 · 启动未确认','desktop-recover','失败窗口保留日志、恢复和重试。后台失败回退另用临时安装实测。'),
    ('聊天 · 图片消息','live-chat','两个客户端间实际收发图片和文字。'),
    ('聊天 · 选中文字','live-selection','拖动选中局部文字，复制时保留原文。没有选区时可以复制整条消息。'),
    ('聊天 · 私发文件','live-chat-files','选择文件或文件夹，向对方发送已发布卡片，或清理中断残留。'),
    ('聊天 · 图片预览','live-photo','可复制图片或另存原件。'),
    ('聊天 · AI 目录授权','live-ai-scope','只向选中的设备开放指定目录。测试使用独立替身。'),
    ('下载 · 浮动进度','live-float','进度环显示第一项任务，侧栏按所有活动下载的总字节计算。'),
    ('下载 · 两项并行与一项排队','live-queue','在本机测试服务中延迟部分文件传输，核对排队、取消与恢复。'),
    ('软件更新 · 等待安装','live-software-ready','两份不同目录的测试程序。进度来自实际下载字节数。'),
    ('软件更新 · 策略','live-software-policy','自动、下载后通知、仅提醒与暂停。'),
    ('软件更新 · 版本回读','live-software-current','选择其中一个目录恢复检查，核对文件版本。'),
    ('反馈 · 反馈历史','live-feedback-history','反馈和附件提交到临时工作区。'),
    ('反馈 · 详情','live-receipt','从本机测试服务回读受理状态。'),
    ('设置 · 迁移后查看旧目录','live-previous','原位置由用户自行检查。确认后只打开目录，保留所有文件。'),
    ('设置 · 已保存的入口','live-gateway-connected','新增或修改后自动刷新。此处仅使用本次的回环连接。'),
    ('工具箱 · 日历','live-calendar','选择提醒日期。'),
    ('工具箱 · 时分秒','live-clock','时、分、秒分别滚动选择。'),
    ('工具箱 · 备忘设置','live-memo','设置截止时间、锁定和桌面透明度。'),
    ('工具箱 · 桌面备忘横条','desktop-memo','取消置顶会保留备忘记录。'),
    ('工具箱 · 定时提醒','desktop-timer','允许稍后提醒的计划可延后确认。'),
    ('共享 · 资源提醒','desktop-resource','来自示例设备的提醒窗口。'),
    ('帮助 · 操作图','live-help','帮助内容与原版图示来自项目内置资源。')
]
def picture(src,out):
    w,h=(486,412) if src.stem in ('desktop-install','desktop-recover') else (458,44) if src.stem=='desktop-memo' else (480,292) if src.stem.startswith('desktop-') else (1260,820)
    pixels=src.read_bytes()
    if len(pixels)!=4*w*h:raise ValueError(str(src))
    Image.frombytes('RGB',(w,h),pixels,'raw','BGRX').save(out,compress_level=6)
    with Image.open(out) as png:
        if png.size!=(w,h):raise ValueError(str(out))
        png.verify()
def export(source,stats_file,out):
    if out.exists() and any(out.iterdir()):raise ValueError('Use a fresh output directory')
    for sub in ['rust','wpf','scenes']:(out/sub).mkdir(exist_ok=True,parents=True)
    metadata=json.loads(stats_file.read_text(encoding='utf-8'))
    if (source/'idle.json').exists():
        metadata['idle']=json.loads((source/'idle.json').read_text(encoding='utf8'))
    if not metadata['validated']['sameFirstSix'] or not metadata['validated']['sameSearchResults']:raise ValueError('incomplete trial')
    manifest={'pages':[page[:2] for page in PAGES],
              'scenes':[[*row,row[1].startswith('desktop-')] for row in SCENES],
              'stats':metadata,'version':tomllib.loads((ROOT/'Cargo.toml').read_text())['package']['version']}
    for label,key,frame in PAGES:
        original=source/'wpf'/(key+'.png')
        with Image.open(original) as image:
            if image.size!=(1260,820):raise ValueError(str(original))
            image.verify()
        shutil.copyfile(original,out/'wpf'/original.name)
        picture(source/(frame+'.raw'),out/'rust'/(key+'.png'))
    for label,key,caption in SCENES:picture(source/(key+'.raw'),out/'scenes'/(key+'.png'))
    (out/'review-data.js').write_text('window.review='+json.dumps(manifest,ensure_ascii=False),encoding='utf-8')
    shutil.copyfile(ROOT/'compare-ui.html',out/'index.html')
    shutil.copyfile(ROOT.parent/'ResourceManager.App/Assets/ResourceManager.png',out/'app.png')
    (out/'measurements.json').write_text(json.dumps(metadata,indent=2,ensure_ascii=False),encoding='utf8')
    if (out.parent/'试用说明.md').is_file() and (out.parent/'RM-Gallery.exe').is_file():
        manual=(ROOT/'TRIAL.md').read_text(encoding='utf8')
        manual=manual.replace('[查看验证记录]', '[原版界面对照与性能数据](review/index.html)　·　[查看验证记录]')
        (out.parent/'试用说明.md').write_text(manual,encoding='utf8')
    print('Verified',len(PAGES),'pairs and',len(SCENES),'feature views in',out)
if __name__=='__main__':
    parser=argparse.ArgumentParser()
    for name in ['source','statistics','output']:parser.add_argument(name,type=Path)
    a=parser.parse_args()
    export(a.source,a.statistics,a.output)
