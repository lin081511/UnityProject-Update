#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
发布一个包体版本到本地服务端。

【在数据流里的位置】整条链路的起点，阶段 A「发布」。
    输入：Unity 构建产物目录 Builds/<版本号>/
    产出：server/packages/<版本号>/  包体本体
          server/manifests/<版本号>.json  文件级 sha256 + 每 256 KB 块的哈希清单
          server/config.json 的 currentVersion  发布开关（--set-latest 时才改）
    下游：server.py 收到客户端请求后，从这里读清单与原始包体字节

发布动作只有两步：「把包放进 packages/<版本>/」+「把 currentVersion 指向它」。
本脚本只是把这两步自动化；手动拷目录 + 手改 config.json 效果完全相同，
因为服务端会自己补生成缺失的清单。

用法：
    python tools/publish.py <包体目录> <版本号> [--set-latest] [--move]

例子：
    python tools/publish.py Builds/1.0.1 1.0.1 --set-latest

做的事：
    1. 把包体目录整体复制到 server/packages/<版本号>/
    2. 重建该版本的清单（含文件级 sha256 与分块哈希）
    3. --set-latest 时把 server/config.json 的 currentVersion 改成这个版本
       （服务端是每次请求重读配置的，改完立刻生效，不需要重启）

发布新版本的完整动作就是「扔包 + 改版本号」，本脚本只是把这两步自动化；
你也可以手动把目录拷进 packages/ 再手改 config.json，服务端会自动补清单。
"""

import argparse
import json
import os
import shutil
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
SERVICE_ROOT = os.path.dirname(HERE)
SERVER_DIR = os.path.join(SERVICE_ROOT, "server")
sys.path.insert(0, SERVER_DIR)

import server as srv  # noqa: E402  复用同一套清单逻辑，避免两处实现漂移


def human(size: int) -> str:
    for unit in ("B", "KB", "MB", "GB"):
        if size < 1024 or unit == "GB":
            return f"{size:.1f} {unit}" if unit != "B" else f"{size} B"
        size /= 1024
    return f"{size:.1f} GB"


def package_exe_names(folder):
    """包体根目录下的主程序 exe（排除崩溃处理器）。正常应该只有一个。"""
    names = []
    if not os.path.isdir(folder):
        return names
    for name in os.listdir(folder):
        low = name.lower()
        if low.endswith(".exe") and "crashhandler" not in low:
            names.append(name)
    return names


def ignore_nonshipping(folder, names):
    """
    copytree 的 ignore 回调：跳过以 DoNotShip 结尾的目录。

    Unity 出包会在根目录留一个 <产品名>_BurstDebugInformation_DoNotShip/
    （Burst 的调试符号，只在开发机上有用）。服务端生成清单时本来就会剪掉它，
    但如果这里不一起跳过，它会被物理拷进 packages/，白白多占一份磁盘。
    """
    skipped = []
    for name in names:
        if name.endswith("DoNotShip") and os.path.isdir(os.path.join(folder, name)):
            skipped.append(name)
    return skipped


def version_key(text):
    """把 1.0.10 这种版本号排成数字序，解析不了的部分按 0 处理。"""
    parts = []
    for piece in str(text).split("."):
        try:
            parts.append(int(piece))
        except ValueError:
            parts.append(0)
    return tuple(parts)


def find_baseline_exe(exclude_version):
    """
    找出「已发布版本」的主程序名，作为本次发布的基准。

    为什么需要这道检查：替换器切换时是按客户端当前运行的 exe 名去新版本目录里找同名文件的，
    找不到就判定切换失败并回滚。所以**发布包的 exe 名必须与线上版本严格一致**，
    否则玩家每次更新都会下载完成后又被回滚，表现为「拉不起更新」。
    """
    if not os.path.isdir(srv.PACKAGES_DIR):
        return None
    candidates = []
    for name in os.listdir(srv.PACKAGES_DIR):
        path = os.path.join(srv.PACKAGES_DIR, name)
        if not os.path.isdir(path) or name == exclude_version:
            continue
        exes = package_exe_names(path)
        if len(exes) == 1:
            candidates.append((version_key(name), name, exes[0]))
    if not candidates:
        return None
    candidates.sort()
    return candidates[-1][1], candidates[-1][2]


def main():
    parser = argparse.ArgumentParser(description="发布包体到本地更新服务端")
    parser.add_argument("source", help="包体目录（如 Builds/1.0.1）")
    parser.add_argument("version", help="版本号（如 1.0.1）")
    parser.add_argument("--set-latest", action="store_true",
                        help="同时把 config.json 的 currentVersion 指向该版本")
    parser.add_argument("--move", action="store_true",
                        help="移动而非复制（省磁盘，但源目录会消失）")
    parser.add_argument("--keep-manifest", action="store_true",
                        help="保留已有清单不重建（默认重建）")
    parser.add_argument("--allow-exe-rename", action="store_true",
                        help="允许主程序改名（默认拒绝：改名会让替换器找不到新版本 exe 并回滚）")
    args = parser.parse_args()

    import re
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args.version):
        parser.error("版本格式应为 1.2.3")
    if not os.path.isfile(srv.SIGN_KEY_PATH):
        parser.error("请先运行 tools/init_project.py")
    source = os.path.abspath(args.source)
    if any(os.path.exists(os.path.join(source, n)) for n in ("updater", "versions", "staging", "logs", "state.json", "layout.json")):
        parser.error("请选择原始 Unity 构建目录，不要发布包含替换器或运行状态的安装目录")
    if not os.path.isdir(source):
        print(f"包体目录不存在：{source}")
        return 1

    target = os.path.join(srv.PACKAGES_DIR, args.version)
    os.makedirs(srv.PACKAGES_DIR, exist_ok=True)
    os.makedirs(srv.MANIFESTS_DIR, exist_ok=True)

    # 发布前检查：主程序 exe 名必须与线上版本一致，否则替换器切换时会找不到新版本 exe
    src_exes = package_exe_names(source)
    if len(src_exes) != 1:
        print("=" * 62)
        print(" 拒绝发布：包体根目录的主程序 exe 数量不对")
        print(f"   目录：{source}")
        print(f"   找到：{src_exes or '（没有 .exe，除了 UnityCrashHandler64.exe）'}")
        print("   正常应该恰好有 1 个游戏 exe。检查一下是不是指错了目录。")
        print("=" * 62)
        return 1

    baseline = find_baseline_exe(args.version)
    if baseline is not None:
        baseline_version, baseline_exe = baseline
        if baseline_exe != src_exes[0] and not args.allow_exe_rename:
            print("=" * 62)
            print(" 拒绝发布：主程序改名了，会导致玩家更新失败")
            print(f"   已发布版本 v{baseline_version} 用的是：{baseline_exe}")
            print(f"   本次包体用的是：            {src_exes[0]}")
            print("")
            print("   替换器切换时按「客户端当前运行的 exe 名」去新版本目录里找同名文件，")
            print("   找不到就判定切换失败并回滚 —— 表现就是「更新下载完、重启后还是老版本」。")
            print("")
            print("   处理办法二选一：")
            print(f"     1) 重新出包，输出名固定为 {baseline_exe}（推荐）")
            print("     2) 确实要改名：加 --allow-exe-rename，但玩家那边必须重装一次")
            print("=" * 62)
            return 1

    if os.path.exists(target):
        parser.error("该版本号已存在，请使用新版本号")

    print(f"复制包体：{source}\n     -> {target}")
    if args.move:
        shutil.move(source, target)
        # move 是整目录搬走，忽略规则不生效，搬完再把 DoNotShip 目录删掉
        for name in os.listdir(target):
            leaf = os.path.join(target, name)
            if name.endswith("DoNotShip") and os.path.isdir(leaf):
                shutil.rmtree(leaf)
                print(f"  跳过非发布目录：{name}")
    else:
        shutil.copytree(source, target, ignore=ignore_nonshipping)

    mpath = srv.manifest_path(args.version)
    if os.path.isfile(mpath) and not args.keep_manifest:
        os.remove(mpath)

    cfg = srv.load_config()
    manifest, err = srv.get_manifest(args.version, cfg)
    if manifest is None:
        print(f"清单生成失败：{err}")
        return 1

    chunk_count = sum(len(f["chunks"]) for f in manifest["files"])
    cdc_files = [f for f in manifest["files"] if f.get("mode") == "cdc"]
    cdc_bytes = sum(f["size"] for f in cdc_files)
    print("-" * 58)
    print(f"版本 {args.version} 已就绪")
    print(f"  文件数   : {manifest['fileCount']}")
    print(f"  总体积   : {human(manifest['totalBytes'])}")
    print(f"  块数     : {chunk_count}（固定块 {cfg['chunkSize']} B，"
          f"CDC 文件按内容切）")
    print(f"  CDC 文件 : {len(cdc_files)} 个 / {human(cdc_bytes)}"
          f"（{cdc_bytes/max(manifest['totalBytes'],1)*100:.1f}% 的包体）")
    print(f"  清单     : {mpath}")

    if not manifest.get("sig"):
        print("清单签名失败，已停止发布")
        return 1
    if args.set_latest:
        srv.save_config({"currentVersion": args.version})
        print(f"当前版本已切换为 {args.version}")
    print("-" * 58)
    return 0


if __name__ == "__main__":
    sys.exit(main())
