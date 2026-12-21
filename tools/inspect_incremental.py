#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
增量率诊断工具：算「这一版要下多少」，并给出各文件的分块复用明细。

【什么时候用】
  · 换了 CDC 参数，想知道能省多少流量 → 先跑 cdc_tune.py 选参数
  · 发布新版本后，想知道玩家实际要下多少 → 跑本脚本
  · 怀疑「又变成全量下载了」→ 跑本脚本，看是不是某个大文件 100% 缺失

【用法】

两个版本号分别指 <旧版本> <新版本>。默认只列需下载量最大的前 12 个文件。

【它怎么算的 —— 与客户端完全一致的语义，别改错】
  fixed 文件：边界等距、与内容无关，块号一一对应，按下标比哈希。
  cdc   文件：边界由内容决定，新旧两版的块号根本不对齐。
              所以必须把【旧文件按它自己的边界】切开得到 {哈希: 偏移} 集合，
              再拿新清单的每一块去查这个集合 —— 内容寻址，不是按位置比。
              写成「拿新清单的 lens 去切旧文件」是错的，那样会算出接近全量的假数字。
"""
import argparse
import hashlib
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)          # UpdateService/
SERVER_DIR = os.path.join(ROOT, "server")

# 按路径精确加载服务端模块，不用 sys.path + import 的方式：
# 拿到的是另一个 server 模块，报 load_config 不存在）。
# 这里直接读文件，保证用的就是本目录下真正的分块实现。
import importlib.util as _ilu  # noqa: E402

_spec = _ilu.spec_from_file_location("_updater_server", os.path.join(SERVER_DIR, "server.py"))
S = _ilu.module_from_spec(_spec)
_spec.loader.exec_module(S)

PACKAGES = os.path.join(SERVER_DIR, "packages")
MANIFESTS = os.path.join(SERVER_DIR, "manifests")


def h(b):
    return hashlib.sha256(b).hexdigest()[:32]


def get_manifest(version):
    """优先用已缓存的清单，没有就现场生成（不写盘，避免污染服务端缓存）。"""
    p = os.path.join(MANIFESTS, f"{version}.json")
    if os.path.isfile(p):
        return json.load(open(p, encoding="utf-8"))
    cfg = S.load_config()
    m, err = S.get_manifest(version, cfg, log=lambda *_: None)
    if m is None:
        raise SystemExit(f"取不到 {version} 的清单：{err}")
    return m


def old_blocks(path, mode, chunk_size):
    """把旧文件按它自己的边界切开，返回 {块哈希: (偏移, 长度)}。"""
    data = open(path, "rb").read()
    if mode == "cdc":
        sizes = S.cdc_cut_sizes(data)
    else:
        sizes = [min(chunk_size, len(data) - o) for o in range(0, len(data), chunk_size)]
        sizes = [s for s in sizes if s > 0]
    index = {}
    off = 0
    for s in sizes:
        dg = h(data[off:off + s])
        index.setdefault(dg, (off, s))
        off += s
    return index, data


def inspect(old_ver, new_ver, show_all=False, compare=False):
    man = get_manifest(new_ver)
    cs = man["chunkSize"]
    old_root = os.path.join(PACKAGES, old_ver)

    rows = []
    tot_need = tot_size = 0
    miss_cnt = hit_cnt = 0

    for f in man["files"]:
        tot_size += f["size"]
        op = os.path.join(old_root, f["path"].replace("/", os.sep))
        if not os.path.isfile(op):
            rows.append((f["path"], f["size"], f["size"], f.get("mode", "fixed")))
            tot_need += f["size"]
            miss_cnt += len(f["chunks"])
            continue

        idx, data = old_blocks(op, f.get("mode", "fixed"), cs)
        need = 0

        if f.get("mode") == "cdc":
            for i, dg in enumerate(f["chunks"]):
                if dg in idx:
                    hit_cnt += 1
                else:
                    miss_cnt += 1
                    need += f["lens"][i]
        else:
            for i in range(len(f["chunks"])):
                off = i * cs
                s = min(cs, f["size"] - off)
                if off + s <= len(data) and h(data[off:off + s]) == f["chunks"][i]:
                    hit_cnt += 1
                else:
                    miss_cnt += 1
                    need += s

        tot_need += need
        rows.append((f["path"], f["size"], need, f.get("mode", "fixed")))

    print(f"{old_ver} → {new_ver}")
    print(f"  文件 {len(man['files'])} 个，共 {tot_size/1048576:.1f} MB，块 {hit_cnt+miss_cnt} 个")
    print(f"  命中 {hit_cnt}，缺失 {miss_cnt}")
    print(f"  需下载 {tot_need/1048576:.2f} MB  = 全量的 {tot_need/max(tot_size,1)*100:.2f}%")

    shown = sorted([r for r in rows if r[2] > 0], key=lambda x: -x[2])
    if not show_all:
        shown = shown[:12]
    if shown:
        print("\n  需下载的文件：")
        for path, sz, need, mode in shown:
            print(f"    {path[-52:]:<54} {mode:<5} {need/1048576:7.2f} MB / {sz/1048576:6.1f} MB "
                  f"({need/max(sz,1)*100:5.1f}%)")
        rest = len([r for r in rows if r[2] > 0]) - len(shown)
        if rest > 0:
            print(f"    …… 另有 {rest} 个文件，合计 "
                  f"{sum(r[2] for r in sorted([r for r in rows if r[2] > 0], key=lambda x: -x[2])[len(shown):])/1048576:.2f} MB")

    if compare:
        print("\n  【对照】若全部按旧方案固定偏移切：")
        base = os.path.join(PACKAGES, old_ver)
        old_need = old_miss = 0
        for f in man["files"]:
            a_p = os.path.join(base, f["path"].replace("/", os.sep))
            b_p = os.path.join(PACKAGES, new_ver, f["path"].replace("/", os.sep))
            b = open(b_p, "rb").read()
            nch = (len(b) + cs - 1) // cs
            a = open(a_p, "rb").read() if os.path.isfile(a_p) else b""
            for i in range(nch):
                off = i * cs
                s = min(cs, len(b) - off)
                if a[off:off + s] != b[off:off + s]:
                    old_need += s
                    old_miss += 1
        print(f"    需下载 {old_need/1048576:.2f} MB，缺失块 {old_miss}")
        if old_need > 0:
            print(f"    降幅 {(1-tot_need/max(old_need,1))*100:.1f}%"
                  f"（{old_need/1048576:.1f} MB → {tot_need/1048576:.1f} MB）")


def main():
    ap = argparse.ArgumentParser(description="增量率诊断：算两个版本之间的真实需下载量")
    ap.add_argument("old")
    ap.add_argument("new")
    ap.add_argument("--detail", action="store_true", help="列出所有有变化的文件")
    ap.add_argument("--compare", action="store_true", help="附带旧方案（全固定偏移）的对照数字")
    a = ap.parse_args()
    inspect(a.old, a.new, a.detail, a.compare)


if __name__ == "__main__":
    main()
