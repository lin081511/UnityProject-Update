#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
CDC 参数调优：在真实的两个版本之间扫描 (align, maskBits, min, max) 组合，
给出「需下载量 / 清单块数」的取舍表，用来决定 server.py 顶部那四个常量。

【为什么需要这个工具】
  参数不是凭感觉定的。调细 → 复用率高但块数暴涨（清单每次启动都要拉一遍、
  请求次数也涨）；调粗 → 清单小但一改就整块重下。
  这个脚本把两头都量化出来，让取舍有据可依。

python tools/cdc_tune.py 1.0.0 1.0.1
"""
import argparse
import os
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
SERVER_DIR = os.path.join(ROOT, "server")
PACKAGES = os.path.join(SERVER_DIR, "packages")

M1 = np.uint64(0xBF58476D1CE4E5B9)
M2 = np.uint64(0x94D049BB133111EB)
U30, U27, U31 = np.uint64(30), np.uint64(27), np.uint64(31)


def cut_sizes(data, bits, lo, hi, align):
    """与 server.py / ChunkUtil.cs 同一个算法的向量化实现（仅用于测量，不参与发布）。"""
    n = len(data)
    m = (n - 8) // align + 1
    if m <= 0:
        return [n]
    w = data[0::align][:m].astype(np.uint64).copy()
    tmp = np.empty_like(w)
    for k in range(1, 8):
        np.left_shift(data[k::align][:m].astype(np.uint64), np.uint64(8 * k), out=tmp)
        w |= tmp
    w ^= w >> U30
    w *= M1
    w ^= w >> U27
    w *= M2
    w ^= w >> U31
    cand = np.flatnonzero((w & np.uint64((1 << bits) - 1)) == 0).astype(np.int64) * align

    sizes, last, i, nc = [], 0, 0, len(cand)
    while last < n:
        if n - last <= lo:
            sizes.append(n - last)
            break
        while i < nc and cand[i] < last + lo:
            i += 1
        if i < nc and cand[i] <= last + hi:
            nxt = int(cand[i]); i += 1
        else:
            nxt = min(last + hi, n)
        sizes.append(nxt - last)
        last = nxt
    return sizes


def measure(pa, pb, bits, lo, hi, align):
    da = np.fromfile(pa, dtype=np.uint8)
    db = np.fromfile(pb, dtype=np.uint8)
    sa = cut_sizes(da, bits, lo, hi, align)
    sb = cut_sizes(db, bits, lo, hi, align)

    def dg(data, sizes):
        out, off = {}, 0
        for s in sizes:
            d = hash(data[off:off + s].tobytes())
            out.setdefault(d, s)
            off += s
        return out

    ha, hb = dg(da, sa), dg(db, sb)
    need = sum(s for d, s in hb.items() if d not in ha)
    return need, len(sb), int(db.nbytes)


def main():
    ap = argparse.ArgumentParser(description="CDC 参数扫描")
    ap.add_argument("old")
    ap.add_argument("new")
    ap.add_argument("--files", type=int, default=0, help="只扫最大的 N 个 CDC 文件（0=全部）")
    a = ap.parse_args()

    old_root = os.path.join(PACKAGES, a.old)
    new_root = os.path.join(PACKAGES, a.new)

    # 挑要测的文件：只看 SerializedFile 型容器（CDC 只作用于这些）
    sys.path.insert(0, SERVER_DIR)
    import importlib.util as ilu
    spec = ilu.spec_from_file_location("_srv", os.path.join(SERVER_DIR, "server.py"))
    srv = ilu.module_from_spec(spec)
    spec.loader.exec_module(srv)

    targets = []
    for cur, subs, names in os.walk(new_root):
        subs[:] = [d for d in subs if not d.endswith("DoNotShip")]
        for n in names:
            p = os.path.join(cur, n)
            rel = os.path.relpath(p, new_root).replace("\\", "/")
            if not os.path.isfile(os.path.join(old_root, rel.replace("/", os.sep))):
                continue
            if srv.chunk_mode_for(rel) != "cdc":
                continue
            targets.append((os.path.getsize(p), rel))
    targets.sort(reverse=True)
    if a.files:
        targets = targets[:a.files]

    print(f"{a.old} → {a.new}，测 {len(targets)} 个 CDC 文件")
    for sz, rel in targets[:6]:
        print(f"  {sz/1048576:7.1f} MB  {rel}")
    print()
    print("align mask MIN     MAX      需下载      占比     块数   清单估算")
    print("-" * 78)

    configs = []
    for align in (8,):
        for bits, lo, hi in ((11, 8192, 131072), (12, 8192, 131072),
                             (12, 8192, 262144), (13, 8192, 262144),
                             (13, 16384, 262144), (14, 16384, 262144)):
            configs.append((align, bits, lo, hi))

    for align, bits, lo, hi in configs:
        need = chunks = total = 0
        for _sz, rel in targets:
            pa = os.path.join(old_root, rel.replace("/", os.sep))
            pb = os.path.join(new_root, rel.replace("/", os.sep))
            n, c, t = measure(pa, pb, bits, lo, hi, align)
            need += n; chunks += c; total += t
        print(f"{align:>4} {bits:>4} {lo:<7} {hi:<8} {need/1048576:7.2f} MB "
              f"{need/max(total,1)*100:6.1f}% {chunks:>7}   {chunks*41/1024:6.0f} KB")

    print("\n注：清单估算按每块 32 字节哈希 + 8 字节长度算，实际 JSON 略有出入。")


if __name__ == "__main__":
    main()
