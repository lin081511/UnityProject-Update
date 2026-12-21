#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
本地增量更新分发服务（只用标准库，无需 pip install）

【在数据流里的位置】
    阶段 A「发布」的终点，阶段 B「更新」的只读数据源。
      上游：tools/publish.py 把包体拷进 packages/<版本>/，并改 config.json 的 currentVersion
      下游：Unity 客户端 UpdateFlow.CheckAsync() 取清单、ChunkDownloader 取字节区间
    重要：本进程不生成任何补丁包。它只做两件事——按包体算出「块哈希清单」，
    以及按客户端请求的 Range 从原始包体里 seek 出对应字节。差异判断全在客户端完成。

职责：
  1. 对外提供「最新版本清单」——读 config.json 里的 currentVersion 决定发哪个版本
  2. 提供包体文件下载，支持 HTTP Range（客户端靠它只取缺失的块）
  3. 清单缺失或包目录比清单新时自动重建，所以发布新版本只需要：
        把包体目录扔进 server/packages/<版本号>/  →  改 config.json 的 currentVersion

启动：
    python server/server.py --host 127.0.0.1   # 临时只给本机用
    python server/server.py --port 9000        # 临时换端口

端点：
    GET /api/manifest                  当前版本清单（客户端检查更新用）
    GET /api/manifest?version=1.0.0    指定版本清单
    GET /api/config                    服务端配置与可用版本（调试用）
    GET /api/stats                     本次运行的传输统计（验证增量率）
    GET /files/<version>/<相对路径>     包体文件，支持 Range
    GET /health                        存活检查

    管理后台（包体管理，无鉴权，只在开发机/内网用）：
    GET  /admin                        管理页 HTML
    GET  /admin/api/packages           包体列表 + 配置 + 磁盘剩余
    GET  /admin/api/stats              运行期传输统计
    GET  /admin/api/config             原始 config.json
    POST /admin/api/set-current        {version} 切线上版本（即刻生效）
    POST /admin/api/delete-package     {version} 删包体+清单+说明
    POST /admin/api/notes              {version,title,notes} 写更新说明
    POST /admin/api/rebuild-manifest   {version} 强制重建清单（会重新签名）
"""

import argparse
import re
import base64
import hashlib
import json
import os
import shutil
import socket
import socketserver
import subprocess
import sys
import tempfile
import threading
import time
from array import array
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote, urlparse, parse_qs

# numpy 只用来加速「候选切点」的向量化计算，属可选加速项：
# 装了就走快路径（几百 MB 秒级），没装走 array('Q') 的纯标准库路径（慢一些但结果完全一致）。
# 两条路径都实现了同一套 splitmix64 混合，因此产出的块边界逐字节相同。
try:
    import numpy as _np
except ImportError:
    _np = None

# 所有路径都相对本文件定位，因此整个 server/ 目录可以直接拷走，不依赖 CWD。
ROOT = os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.path.join(ROOT, "config.json")
PACKAGES_DIR = os.path.join(ROOT, "packages")
MANIFESTS_DIR = os.path.join(ROOT, "manifests")
# 更新说明（运营文案），由编辑器的一键发布窗口写入 notes/<版本>.json。
# 与清单分开放：清单是签名的，说明是随时可改的展示文案，两者生命周期不同。
NOTES_DIR = os.path.join(ROOT, "notes")

# 清单签名用的 RSA 私钥（PKCS#8 PEM）。公钥由初始化工具写入 Unity 工程的 Resources。
# 私钥不入库（.gitignore 已挡 *_priv.pem），丢失后只能换钥 + 重新发客户端，
# 所以务必另存一份到发布机之外的介质。
SIGN_KEY_PATH = os.path.join(ROOT, "keys", "updater_priv.pem")


def _resolve_openssl() -> str:
    """
    解析 openssl 可执行文件的**绝对路径**，找不到就明确报错。

    为什么不能只写裸名 "openssl"：双击 start_server.cmd 启动时，进程继承的是
    系统/用户 PATH，里面通常只有 Git 的 mingw64/bin，**没有 usr/bin** —— 而
    openssl.exe 恰恰在 usr/bin 下。于是 subprocess 抛 WinError 2（找不到文件），
    清单静默变成「无签名」，客户端验签失败、更新链断掉，但服务日志表面上一切正常。

    顺序：环境变量 OPENSSL_BIN → 已知安装位置 → PATH 里碰碰运气。
    """
    override = os.environ.get("OPENSSL_BIN")
    if override:
        if os.path.isfile(override) or shutil.which(override):
            return override
        raise RuntimeError("环境变量 OPENSSL_BIN 指向的文件不存在：%s" % override)

    # Git for Windows 的典型安装位置：openssl 在 usr/bin，而 PATH 里只有 mingw64/bin。
    candidates = [
        os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), ".local-openssl", "Library", "bin", "openssl.exe"),
        r"C:\Program Files\Git\usr\bin\openssl.exe",
        r"C:\Program Files (x86)\Git\usr\bin\openssl.exe",
        os.path.join(os.path.expanduser("~"), r"scoop\apps\git\current\usr\bin\openssl.exe"),
    ]
    for c in candidates:
        if os.path.isfile(c):
            return c

    found = shutil.which("openssl")
    if found:
        return found

    raise RuntimeError(
        "找不到 openssl 可执行文件。请安装 Git for Windows（自带 openssl），"
        "或用环境变量 OPENSSL_BIN 指定完整路径，例如 "
        r"OPENSSL_BIN=C:\Program Files\Git\usr\bin\openssl.exe")


# 清单签名算法标识，写进清单让客户端知道该怎么验。目前只有一种，留字段是为将来换算法留口子。
SIGN_ALG = "rsa-sha256-pkcs1"

# 缺省配置：config.json 缺字段时用它补，避免发布时漏写一项就崩。
DEFAULT_CONFIG = {
    "currentVersion": "",  # 「发布」的唯一开关，客户端只认这个值
    "platform": "windows-x64",  # 写进清单，客户端可用来做平台校验
    "host": "127.0.0.1",        # 监听地址；0.0.0.0 表示开放给局域网
    "port": 8787,
    "chunkSize": 262144,        # 256 KB，客户端按清单里的同名字段切块，两边必须一致
    "minUpdaterVersion": "1.0.0",
}


def local_ipv4_addresses():
    """本机的局域网 IPv4（用于在启动时把可访问地址打印出来）。"""
    ips = []
    try:
        for ip in socket.gethostbyname_ex(socket.gethostname())[2]:
            if not ip.startswith("127."):
                ips.append(ip)
    except OSError:
        pass
    if not ips:
        # 主机名解析不出来时，用「连外网时用的本机地址」兜底
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            try:
                s.connect(("8.8.8.8", 80))
                ip = s.getsockname()[0]
                if not ip.startswith("127."):
                    ips.append(ip)
            finally:
                s.close()
        except OSError:
            pass
    return ips

# 这些目录不该进包体：Unity 构建附带的调试信息，玩家机器用不到。
# 实际目录名常带产品名前缀（如 Game_BurstDebugInformation_DoNotShip），所以按后缀判断。
def is_excluded_dir(name: str) -> bool:
    """剪枝规则：目录名以 DoNotShip 结尾就不下钻、不进清单。"""
    return name.endswith("DoNotShip")

# 传输统计：按版本累计实际发出的字节数，用来证明「只下了差异块」。
# ThreadingHTTPServer 是多线程的，写统计必须加锁。
_stats_lock = threading.Lock()
_stats = {"totalBytes": 0, "requests": 0, "perVersion": {}, "startedAt": time.time()}


def load_config():
    """每次请求都重读，改完 config.json 立刻生效，不用重启服务。"""
    cfg = dict(DEFAULT_CONFIG)
    if os.path.isfile(CONFIG_PATH):
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            cfg.update(json.load(f))
    return cfg


# 管理端「读-改-写」config.json 的互斥锁。只防同进程内的并发请求，
# 跨进程（另开一个服务实例）仍可能撞上 —— 管理页是单人操作，别同时开两个。
_config_write_lock = threading.Lock()


def save_config(cfg: dict):
    """
    写回 config.json。只覆盖 config.json，不碰 DEFAULT_CONFIG，
    所以字段顺序保持与手写的一致（发布脚本 publish.py 也读这个文件）。

    用「临时文件 + os.replace」原子替换，避免服务端在写盘中途读到半截 JSON
    （那时 load_config() 会抛 ValueError，整个请求 500）。
    """
    with _config_write_lock:
        current = load_config()
        current.update(cfg)
        with tempfile.NamedTemporaryFile(
            mode="w", encoding="utf-8", dir=os.path.dirname(CONFIG_PATH),
            prefix="config.json.", suffix=".tmp", delete=False
        ) as f:
            tmp = f.name
            try:
                json.dump(current, f, ensure_ascii=False, indent=2)
                f.write("\n")
                f.close()
                # Windows 读取配置时可能临时禁止替换，保留原子写入并有限重试。
                for attempt in range(11):
                    try:
                        os.replace(tmp, CONFIG_PATH)
                        break
                    except PermissionError as exc:
                        if getattr(exc, "winerror", None) not in (5, 32, 33) or attempt == 10:
                            raise
                        time.sleep(min(0.025 * 2 ** attempt, 0.4))
            finally:
                if os.path.exists(tmp):
                    os.unlink(tmp)


def free_space(directory: str):
    """磁盘剩余空间（字节）。盘符不存在时返回 None。"""
    try:
        return shutil.disk_usage(directory).free
    except OSError:
        return None


def dir_stats(directory: str):
    """
    目录的「文件数 + 实际占用字节」。用 st_size 累加而不是 st_blocks，
    因为包体是单个大文件，两者基本一致，且在 Windows 上 st_blocks 不可靠。
    """
    count = 0
    total = 0
    if not os.path.isdir(directory):
        return 0, 0
    for cur, sub, names in os.walk(directory):
        sub[:] = [d for d in sub if not is_excluded_dir(d)]
        for name in names:
            try:
                total += os.path.getsize(os.path.join(cur, name))
                count += 1
            except OSError:
                pass
    return count, total


def package_exe_name(version: str):
    """
    包体根目录的主程序 exe 名（排除 UnityCrashHandler64.exe）。
    返回 None 表示目录里没有或不止一个 —— 后者说明包体本身有问题。
    """
    pkg = os.path.join(PACKAGES_DIR, version)
    if not os.path.isdir(pkg):
        return None
    exes = []
    for name in os.listdir(pkg):
        low = name.lower()
        if low.endswith(".exe") and "crashhandler" not in low:
            exes.append(name)
    return exes[0] if len(exes) == 1 else None


def manifest_summary(version: str):
    """
    读已有清单的摘要（不触发重建）。

    管理端展示「文件数 / 总体积 / 分块模式 / 是否有签名」，都直接取清单缓存文件的字段；
    没有清单时返回 None，不做任何代价高昂的扫描 —— 重建一个 1 GB 包体要几十秒，
    打开管理页绝不能干这个。
    """
    path = manifest_path(version)
    if not os.path.isfile(path):
        return None
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError):
        return None
    files = data.get("files") or []
    cdc = [f for f in files if f.get("mode") == "cdc"]
    return {
        "fileCount": data.get("fileCount", len(files)),
        "totalBytes": data.get("totalBytes", 0),
        "chunkSize": data.get("chunkSize"),
        "chunkCount": sum(len(f.get("chunks") or []) for f in files),
        "cdcFileCount": len(cdc),
        "generatedAt": data.get("generatedAt"),
        "hasSignature": bool(data.get("sig")),
        "sigAlg": data.get("sigAlg"),
    }


def version_key(text: str):
    """把 1.0.10 排成数字序，解析不了的段按 0 处理（与 publish.py 一致）。"""
    parts = []
    for piece in str(text).split("."):
        try:
            parts.append(int(piece))
        except ValueError:
            parts.append(0)
    return tuple(parts)


def list_packages():
    """
    列出所有包体版本及其状态，供管理端渲染。

    每个版本给：大小、文件数、exe 名、清单摘要、说明、是否线上版本、
    以及「与线上版本同 exe 名」的检查结果（exe 改名会让替换器回滚）。
    """
    cfg = load_config()
    current = cfg.get("currentVersion")
    result = []
    if not os.path.isdir(PACKAGES_DIR):
        return result

    for name in sorted(os.listdir(PACKAGES_DIR), key=version_key):
        path = os.path.join(PACKAGES_DIR, name)
        if not os.path.isdir(path):
            continue
        file_count, total_bytes = dir_stats(path)
        manifest = manifest_summary(name)
        notes = load_notes(name)
        result.append({
            "version": name,
            "fileCount": file_count,
            "totalBytes": total_bytes,
            "exeName": package_exe_name(name),
            "manifest": manifest,
            "notes": notes if notes else None,
            "isCurrent": name == current,
            "hasPackage": True,
        })
    return result


def delete_package(version: str, cfg: dict):
    """
    删掉一个版本的包体与清单（可选连说明一起删）。

    红线：**不允许删当前线上版本**。删了它 /api/manifest 会 404，
    所有客户端下次检查都判「跳过更新」，看着像服务挂了却没有任何报错。
    真要下线某个版本，先切 currentVersion 到别的版本，再删。
    """
    if version == cfg.get("currentVersion"):
        return False, ("不能删除当前线上版本（currentVersion = %s）。"
                       "请先把 currentVersion 切到别的版本再删。" % version)
    pkg = os.path.join(PACKAGES_DIR, version)
    if not os.path.isdir(pkg):
        return False, "包体目录不存在：packages/%s" % version
    try:
        shutil.rmtree(pkg)
    except OSError as e:
        return False, "删除包体失败（可能被进程占用）：%s" % e

    removed = []
    mp = manifest_path(version)
    if os.path.isfile(mp):
        try:
            os.remove(mp)
            removed.append("清单")
        except OSError:
            pass
    np_ = notes_path(version)
    if os.path.isfile(np_):
        try:
            os.remove(np_)
            removed.append("更新说明")
        except OSError:
            pass
    return True, "已删除 packages/%s%s" % (
        version, ("（含" + "、".join(removed) + "）") if removed else "")


def update_notes(version: str, title: str, notes: str):
    """
    改某版本的更新说明（管理端编辑）。

    说明不进签名、不进清单缓存，所以改完立刻对下一个请求生效，无需重建清单、无需重启。
    """
    if not os.path.isdir(os.path.join(PACKAGES_DIR, version)):
        return False, "包体目录不存在：packages/%s" % version
    existed = os.path.isfile(notes_path(version))
    payload = {
        "version": version,
        "title": title or "",
        "notes": notes or "",
        "published": load_config().get("currentVersion") == version,
        "publishedAt": int(time.time()),
    }
    os.makedirs(NOTES_DIR, exist_ok=True)
    tmp = notes_path(version) + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(payload, f, ensure_ascii=False, indent=2)
        f.write("\n")
    os.replace(tmp, notes_path(version))
    return True, ("已更新 %s 的更新说明" % version) if existed else ("已为 %s 创建更新说明" % version)


def sha256_hex(data: bytes) -> str:
    """完整 sha256，供外部复用；清单里文件级哈希用的就是这个。"""
    return hashlib.sha256(data).hexdigest()


def chunk_hash(data: bytes) -> str:
    """
    块哈希取 sha256 前 16 字节，清单体积减半（方案 6.2 的建议）。
    客户端 ChunkUtil.HashChunk() 必须是同一算法：sha256 → 取前 16 字节 → 小写 hex。
    两端只要有一处不一致，所有块都会被判成「缺失」，退化成全量下载。
    """
    return hashlib.sha256(data).hexdigest()[:32]


# =============================================================================
# 分块策略：两种，按文件类型选
#
#   FIXED（固定偏移）  第 i 块 = [i*chunkSize, min((i+1)*chunkSize, size))
#     适用于 .resS / .resource / .dll / .exe —— 这些文件内部是顺序存储的二进制数据，
#     增删内容不会改动已有字节的位置，固定偏移天然对齐，复用率本来就接近 100%。
#     它还有个 CDC 比不了的优势：块号 × chunkSize 直接就是偏移，O(1) 定位、清单里
#     不用额外记录每块长度，清单可以很小。
#
#   CDC（内容定义分块）用于 Unity 的 SerializedFile 型容器：*.assets、level*、
#     globalgamemanagers。按内容匹配可以复用偏移变化后的数据块。
# CDC 参数须与 Unity 客户端同步。
#   ALIGN=8     切点落在 8 字节边界 —— Unity 的对齐单位，且可用 array('Q') 按字索引
#   MASK=2^12-1 平均 4 KB 一个候选点，配合 MIN 后平均块约 15 KB
#   MIN=8192    块不小于 8 KB，避免碎块把清单和请求次数顶上去
#   MAX=131072  块不大于 128 KB，避免大段未变区域里夹一点改动就得整块重下
# 三个参数必须与客户端 ChunkUtil.cdcCutPoints() 完全一致，否则块边界错位、全部判缺失。
# =============================================================================
CHUNK_MODE_FIXED = "fixed"
CHUNK_MODE_CDC = "cdc"

CDC_ALIGN = 8
CDC_MASK_BITS = 12
CDC_MIN_SIZE = 8192
CDC_MAX_SIZE = 131072

# splitmix64 的混合常量：把 8 字节内容雪崩成一个伪随机 64 位数。
# 用它而不是多项式滚动哈希，是因为它对「内容相同则结果相同」是纯粹的逐窗口函数，
# 只看固定位置上的 8 个字节 —— 这正是 CDC 能在文件内容平移后仍切出相同块的原因。
_SM_MUL1 = 0xBF58476D1CE4E5B9
_SM_MUL2 = 0x94D049BB133111EB
_U64 = 0xFFFFFFFFFFFFFFFF
_SM_MUL1_RED = _SM_MUL1 & 0xFFFFFFFF
_SM_MUL2_RED = _SM_MUL2 & 0xFFFFFFFF


def _mix64(x: int) -> int:
    """splitmix64 finalizer：x -> 雪崩后的 64 位整数（纯标量版，供无 numpy 时用）。"""
    x = (x ^ (x >> 30)) & _U64
    x = (x * _SM_MUL1) & _U64
    x = (x ^ (x >> 27)) & _U64
    x = (x * _SM_MUL2) & _U64
    return (x ^ (x >> 31)) & _U64


def _cdc_candidates_numpy(data: bytes):
    """numpy 快路径：返回所有满足 MASK 条件的候选切点偏移（8 字节对齐）。"""
    n = len(data)
    m = (n - 8) // CDC_ALIGN + 1
    if m <= 0:
        return _np.empty(0, dtype=_np.int64)
    # 窗口 i = data[i*8 : i*8+8] 的小端 64 位整数。
    # 按 8 字节步长取列再逐列左移拼接，等价于逐窗口读 8 字节，但全程向量化。
    # 注意这里用「整段切片再截断」而不是 frombuffer(offset=...)：窗口 i 的最后一个
    # 字节下标是 i*8+7，当 i 取到 m-1 时正好触及文件末尾，带 offset 的 frombuffer
    # 会因越界报错。
    base = _np.frombuffer(data, dtype=_np.uint8)
    w = base[0::CDC_ALIGN][:m].astype(_np.uint64).copy()
    tmp = _np.empty_like(w)
    for k in range(1, 8):
        col = base[k::CDC_ALIGN][:m].astype(_np.uint64)
        _np.left_shift(col, _np.uint64(8 * k), out=tmp)
        w |= tmp
    w ^= w >> _np.uint64(30)
    w *= _np.uint64(_SM_MUL1)
    w ^= w >> _np.uint64(27)
    w *= _np.uint64(_SM_MUL2)
    w ^= w >> _np.uint64(31)
    mask = _np.uint64((1 << CDC_MASK_BITS) - 1)
    return _np.flatnonzero((w & mask) == 0).astype(_np.int64) * CDC_ALIGN


def _cdc_candidates_pure(data: bytes):
    """纯标准库路径：用 array('Q') 一次解出全部 8 字节字，再逐位混合。"""
    n = len(data)
    m = (n - 8) // CDC_ALIGN + 1
    if m <= 0 or CDC_ALIGN != 8:
        # ALIGN 必须是 8，array('Q') 才能按字一一对应
        return []
    words = array('Q')
    words.frombytes(data[:m * CDC_ALIGN])
    mask = (1 << CDC_MASK_BITS) - 1
    return [i * CDC_ALIGN for i, x in enumerate(words) if (_mix64(x) & mask) == 0]


def cdc_cut_sizes(data: bytes):
    """
    计算 CDC 各块长度（按顺序），返回 list。所有块之和恰好等于 len(data)。

    贪心规则（与客户端逐字节一致）：
      从上一块的末尾 last 出发，在候选点里取第一个满足 offset >= last+MIN 的点；
      若它在 last+MAX 之内就切在那里，否则退化为硬切 last+MAX。
      最后一块按文件末尾收尾，允许小于 MIN。
    """
    n = len(data)
    if n <= 0:
        return []
    if n <= CDC_MIN_SIZE:
        return [n]

    cand = _cdc_candidates_numpy(data) if _np is not None else _cdc_candidates_pure(data)
    nc = len(cand)

    sizes = []
    last = 0
    i = 0
    while last < n:
        if n - last <= CDC_MIN_SIZE:
            # 剩余不足一个最小块，直接收到末尾，避免出现极小的尾块
            sizes.append(n - last)
            break
        limit_min = last + CDC_MIN_SIZE
        limit_max = last + CDC_MAX_SIZE
        while i < nc and cand[i] < limit_min:
            i += 1
        if i < nc and cand[i] <= limit_max:
            nxt = int(cand[i])
            i += 1
        else:
            nxt = min(limit_max, n)
        if nxt <= last:
            nxt = min(limit_max, n)
        sizes.append(nxt - last)
        last = nxt
    return sizes


def chunk_mode_for(rel_path: str) -> str:
    """
    按文件类型选分块策略。判断只看文件名，两端必须给出一致结论。

    CDC 只用于 Unity 的 SerializedFile 容器：
      · *.assets            （sharedassets*/resources/globalgamemanagers.assets …）
      · level{0..9}         （无扩展名的场景文件）
      · globalgamemanagers  （无扩展名，全局管理器）
    其余一律 FIXED。特别注意 **.assets.resS / *.resource 必须排除**：
    它们是顺序资源数据，使用固定偏移，
    套用 CDC 只会平白把块数从 1565 提到上万，清单和请求次数都变差。
    """
    name = os.path.basename(rel_path).lower()
    if name.endswith(".ress") or name.endswith(".resource"):
        return CHUNK_MODE_FIXED
    if name.endswith(".assets"):
        return CHUNK_MODE_CDC
    if name == "globalgamemanagers":
        return CHUNK_MODE_CDC
    if len(name) == 6 and name.startswith("level") and name[5].isdigit():
        return CHUNK_MODE_CDC
    return CHUNK_MODE_FIXED


def canonical_payload(manifest: dict) -> bytes:
    """
    构造待签名的规范串（canonical form）。

    【为什么不能直接签整份清单 JSON】
    清单是 JSON，同一个对象可以有无数种合法字节表示：键顺序、空格、整数写法、
    Unicode 转义与否。Python 的 json.dump 与 .NET 的 JsonConvert 产出的字节必然不同，
    客户端也就永远无法重建出同一串字节来验签。所以只签「由字段值拼出的固定文本」，
    两端各自构造，逐字节一致。

    【签什么、不签什么】
      签：version / platform / minUpdaterVersion / chunkSize / chunking 参数 + 文件摘要
          文件摘要 = 对每条 "path:size:sha256" 按 path 排序后 sha256（覆盖全部文件的内容指纹）
      不签：generatedAt / totalBytes / fileCount / chunks
          · generatedAt 只是在每次重建时变，签进去会让「内容没变但时间变了」的清单无法复用
          · totalBytes / fileCount 完全由 files 推导，签 files 已隐含
          · chunks 是块级哈希，客户端拼装完成后会用 files 里的整文件 sha256 兜底校验，
            改块哈希只能让更新失败，改不出被投毒的文件

    改动本函数（包括加一行、改变分隔符、换字段顺序）必须同步改客户端
    UnityPackage/Runtime/ManifestVerifier.cs 的 BuildCanonicalPayload，否则全量验签失败。
    """
    lines = []
    for f in sorted(manifest["files"], key=lambda x: x["path"]):
        lines.append("%s:%d:%s" % (f["path"], f["size"], f["sha256"]))
    files_digest = hashlib.sha256("\n".join(lines).encode("utf-8")).hexdigest()

    ck = manifest["chunking"]
    text = "\n".join([
        "unity-project-update-v1",
        "version:" + manifest["version"],
        "platform:" + manifest["platform"],
        "minUpdaterVersion:" + manifest["minUpdaterVersion"],
        "chunkSize:" + str(int(manifest["chunkSize"])),
        "chunking:%d/%d/%d/%d" % (ck["align"], ck["maskBits"], ck["minSize"], ck["maxSize"]),
        "files:" + files_digest,
    ])
    return text.encode("utf-8")


def sign_manifest(manifest: dict) -> str:
    """
    用 RSA 私钥对规范串签名，返回 Base64（256 字节 → 344 字符）。

    走 openssl 命令行而不是 Python 库：使用标准库即可，「只用标准库，无需 pip install」，
    而标准库没有非对称签名能力。openssl dgst 从 stdin 读待签数据，不落临时文件。

    客户端用随包发布的 RSA 公钥验签（PKCS#1 v1.5 + SHA-256），与这里严格对应：
      openssl dgst -sha256 -sign   ≡   RSA.SignData(..., SHA256, Pkcs1)
      openssl dgst -sha256 -verify ≡   RSA.VerifyData(..., SHA256, Pkcs1)
    """
    if not os.path.isfile(SIGN_KEY_PATH):
        raise RuntimeError("签名私钥不存在: %s" % SIGN_KEY_PATH)
    payload = canonical_payload(manifest)
    openssl = _resolve_openssl()
    try:
        proc = subprocess.run(
            [openssl, "dgst", "-sha256", "-sign", SIGN_KEY_PATH],
            input=payload, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    except OSError as e:
        raise RuntimeError("无法执行 openssl（%s）：%s。"
                           "可用环境变量 OPENSSL_BIN 指定完整路径。"
                           % (openssl, e))
    if proc.returncode != 0:
        raise RuntimeError("openssl 签名失败：%s"
                           % proc.stderr.decode("utf-8", "replace").strip())
    return base64.b64encode(proc.stdout).decode("ascii")


def build_manifest(pkg_dir: str, version: str, platform: str, chunk_size: int,
                   min_updater_version: str) -> dict:
    """
    扫描包体目录，生成版本清单（文件级哈希 + 分块哈希）。

    分块按文件类型分流（判据见 chunk_mode_for）：
      · fixed  —— 块 i 对应 [i*chunk_size, min((i+1)*chunk_size, size))，最后一块可不满
      · cdc    —— 按内容算切点，块长度不定，清单里用 lens[] 记录每块长度

    清单结构：
      · 每个文件 {path, size, sha256, mode, lens?, chunks[]}
      · mode="fixed" 时省略 lens（块长可由 chunkSize 推出来，省一大截清单体积）
      · mode="cdc"   时 lens 与 chunks 等长，累加等于 size
      · 顶层 chunking 段记录 CDC 参数，客户端据此校验自己算的边界是否同源

    signature 是「相对路径:大小」列表的哈希，用于判断缓存清单是否过期（见 get_manifest）。
    """
    files = []
    sig_items = []
    for cur_dir, sub_dirs, names in os.walk(pkg_dir):
        # 原地剪枝，别下钻到不该发布的目录
        sub_dirs[:] = sorted(d for d in sub_dirs if not is_excluded_dir(d))
        names.sort()
        for name in names:
            full = os.path.join(cur_dir, name)
            if not os.path.isfile(full):
                continue
            rel = os.path.relpath(full, pkg_dir).replace("\\", "/")
            mode = chunk_mode_for(rel)
            blocks = []
            sizes = None
            file_hash = hashlib.sha256()

            if mode == CHUNK_MODE_CDC:
                # CDC 必须整文件在内存里：候选点要看任意位置的 8 字节窗口。
                # .resS 那类几百 MB 的仍然走下面的流式路径。
                with open(full, "rb") as f:
                    data = f.read()
                size = len(data)
                file_hash.update(data)
                sizes = cdc_cut_sizes(data)
                off = 0
                for s in sizes:
                    blocks.append(chunk_hash(data[off:off + s]))
                    off += s
                if off != size:  # 防御：切分必须严丝合缝，否则拼装必错
                    raise RuntimeError(f"CDC 分块长度与文件大小不符：{rel} {off} != {size}")
                del data
            else:
                # 固定偏移：流式读，几百 MB 的 .resS 也只占一个 chunk_size 的缓冲
                size = 0
                with open(full, "rb") as f:
                    while True:
                        block = f.read(chunk_size)
                        if not block:
                            break
                        size += len(block)
                        file_hash.update(block)  # 顺带累出整文件哈希，拼装后用它兜底校验
                        blocks.append(chunk_hash(block))

            sig_items.append(f"{rel}:{size}")
            entry = {
                "path": rel,
                "size": size,
                "sha256": file_hash.hexdigest(),
                "mode": mode,
                "chunks": blocks,
            }
            if mode == CHUNK_MODE_CDC:
                entry["lens"] = sizes
            files.append(entry)
    return {
        "version": version,
        "platform": platform,
        "minUpdaterVersion": min_updater_version,
        "chunkSize": chunk_size,
        "chunking": {
            "align": CDC_ALIGN,
            "maskBits": CDC_MASK_BITS,
            "minSize": CDC_MIN_SIZE,
            "maxSize": CDC_MAX_SIZE,
        },
        "generatedAt": time.time(),
        "signature": hashlib.sha256("\n".join(sig_items).encode("utf-8")).hexdigest(),
        "fileCount": len(files),
        "totalBytes": sum(f["size"] for f in files),
        "files": files,
    }


def _chunking_matches(manifest: dict) -> bool:
    """
    清单里的 CDC 参数是否与当前代码一致。
    缺字段（旧版清单）或参数不同，一律判为不匹配 → 触发重建。
    参数变了块边界就全变，旧清单的块哈希与新算法的边界不通用。
    """
    meta = manifest.get("chunking")
    if not isinstance(meta, dict):
        return False
    return (meta.get("align") == CDC_ALIGN
            and meta.get("maskBits") == CDC_MASK_BITS
            and meta.get("minSize") == CDC_MIN_SIZE
            and meta.get("maxSize") == CDC_MAX_SIZE)


def dir_signature(directory: str) -> str:
    """
    包目录指纹：相对路径 + 文件大小。

    为什么不能只看 mtime：Windows 下 rename 不会改文件的 mtime，
    把 exe 换个名字后目录看起来"没变化"，清单里就会一直留着旧路径，
    客户端拿着旧路径去下载，服务端找不到文件 → 404。
    指纹把文件名也纳入哈希，改名、增删文件都会变；同大小的内容修改则靠 mtime 兜住。
    """
    items = []
    for cur_dir, sub_dirs, names in os.walk(directory):
        sub_dirs[:] = sorted(d for d in sub_dirs if not is_excluded_dir(d))
        for name in sorted(names):
            full = os.path.join(cur_dir, name)
            rel = os.path.relpath(full, directory).replace("\\", "/")
            try:
                items.append(f"{rel}:{os.path.getsize(full)}")
            except OSError:
                pass
    return hashlib.sha256("\n".join(items).encode("utf-8")).hexdigest()


def manifest_path(version: str) -> str:
    """清单缓存的固定落点：manifests/<版本>.json，可随时删除，下次请求会重建。"""
    return os.path.join(MANIFESTS_DIR, f"{version}.json")


def notes_path(version: str) -> str:
    """更新说明的落点：notes/<版本>.json，由编辑器一键发布窗口写入。"""
    return os.path.join(NOTES_DIR, f"{version}.json")


def load_notes(version: str):
    """
    读更新说明，供客户端在「发现新版本」弹窗里显示。

    刻意**不写进清单缓存文件**，只在响应时附加：说明是运营文案，随时可能改，
    而清单缓存是按包体内容失效的（改了说明不该触发几十秒的清单重建）。
    也不进签名：规范串（canonical_payload）只覆盖 version/platform/chunking/files，
    说明只当展示用，不承载任何信任决策 —— 篡改它最多是文案变丑，不影响字节校验。
    """
    path = notes_path(version)
    if not os.path.isfile(path):
        return None
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError):
        return None
    if not isinstance(data, dict):
        return None
    return {
        "title": str(data.get("title") or ""),
        "notes": str(data.get("notes") or ""),
    }


def newest_mtime(directory: str) -> float:
    """包目录里最新文件的 mtime，用来判断「内容被改过但文件名没变」。"""
    newest = 0.0
    for cur_dir, _sub, names in os.walk(directory):
        for name in names:
            try:
                newest = max(newest, os.path.getmtime(os.path.join(cur_dir, name)))
            except OSError:
                pass
    return newest


def get_manifest(version: str, cfg: dict, log=print):
    """
    优先用缓存的清单；清单缺了或包目录更新过就重建。

    三重校验，任一不符即重建：
      1. chunkSize 是否与当前配置一致（改了块大小，旧清单的分块边界全错）
      2. dir_signature 是否一致（兜住「改名但 mtime 不变」）
      3. 是否没有比清单生成时间更新的文件（兜住「同名内容被覆盖」）

    额外的一条（rev 2 起）：清单必须带 chunking 段，且参数与当前代码一致。
    旧版清单没有这个字段，里面的块是按固定偏移切的，与新算法的 CDC 边界不通用，
    必须重建；chunking 参数被调过也一样 —— 参数变了块边界就全变，块哈希不可比。
    """
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        return None, "invalid version"
    pkg_dir = os.path.join(PACKAGES_DIR, version)
    if not os.path.isdir(pkg_dir):
        return None, f"包目录不存在: packages/{version}"

    os.makedirs(MANIFESTS_DIR, exist_ok=True)
    path = manifest_path(version)
    if os.path.isfile(path):
        try:
            with open(path, "r", encoding="utf-8") as f:
                cached = json.load(f)
            # 三重校验：块大小一致 / 路径+大小指纹一致 / 没有比清单更新的文件。
            # 指纹这一项专门用来兜住「文件被改名但 mtime 没变」的情况。
            if cached.get("chunkSize") == cfg["chunkSize"] \
                    and cached.get("signature") == dir_signature(pkg_dir) \
                    and cached.get("generatedAt", 0) >= newest_mtime(pkg_dir) \
                    and _chunking_matches(cached):
                # 但内容本身有效。这时不该整份重建（几十秒），只补签一次并回写。
                if cached.get("sig") and cached.get("sigAlg") == SIGN_ALG:
                    return cached, None
                return _sign_and_store(cached, path, log), None
            log(f"[manifest] {version} 包目录或分块参数有变化，重建清单")
        except (OSError, ValueError):
            log(f"[manifest] {version} 清单损坏，重建")

    log(f"[manifest] 正在生成 {version} ...")
    started = time.time()
    manifest = build_manifest(
        pkg_dir, version, cfg["platform"], cfg["chunkSize"], cfg["minUpdaterVersion"])
    with open(path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, ensure_ascii=False, separators=(",", ":"))
    log(f"[manifest] {version} 完成：{manifest['fileCount']} 个文件 / "
        f"{manifest['totalBytes'] / 1048576:.1f} MB，用时 {time.time() - started:.2f}s")
    return _sign_and_store(manifest, path, log), None


# 最后一次清单签名失败的原因；None = 正常。
# 由 _sign_and_store 维护，/health 读它 —— 让「签名静默死掉」这种故障能被探活发现。
_sign_error = None


def _sign_and_store(manifest: dict, path: str, log=print) -> dict:
    """
    给清单补签名并回写缓存文件。

    签名是「内容」的函数，内容不变签名就不变，所以签完存进缓存文件，
    后续命中缓存直接连 sig 一起返回，不会每次请求都起一次 openssl（那要几十毫秒）。


    原来的注释说「宁可发出无签名清单让客户端按策略降级，也不要让服务不可用」。
    实际后果是——openssl 找不到 / 私钥丢了 时，服务照常 200，只是清单里没有 sig；
    客户端验签失败、更新链断掉，而服务日志和 /health 一切正常，谁都看不出问题。

    现在的口径：签名失败 = 服务不可用级别的错误，写 ERROR 日志并在内存里记下原因，
    由 /health 暴露成 unhealthy。清单仍然照发（只是没签名，客户端会拒绝，
    不至于让运维连页面都打不开），但绝不再冒充「正常」。
    """
    global _sign_error
    try:
        manifest["sig"] = sign_manifest(manifest)
        manifest["sigAlg"] = SIGN_ALG
        _sign_error = None
    except Exception as e:  # noqa: BLE001 —— 记账后照发，但必须让人看见
        _sign_error = str(e)
        log("[manifest] ❌ 签名失败，本次清单无签名（客户端会拒绝）：%s" % e)
        manifest.pop("sig", None)
        manifest.pop("sigAlg", None)
        return manifest
    try:
        with open(path, "w", encoding="utf-8") as f:
            json.dump(manifest, f, ensure_ascii=False, separators=(",", ":"))
    except OSError as e:
        log("[manifest] 签名已生成但回写缓存失败：%s" % e)
    return manifest


def available_versions():
    """packages/ 下的子目录名即版本号，供 /api/config 调试展示。"""
    if not os.path.isdir(PACKAGES_DIR):
        return []
    return sorted(
        d for d in os.listdir(PACKAGES_DIR)
        if os.path.isdir(os.path.join(PACKAGES_DIR, d)))


def parse_range(header: str, file_size: int):
    """
    解析单区间 bytes=start-end，返回 (start, end)；不合法返回 None。

    只支持单区间是刻意简化：客户端 ChunkDownloader 会把相邻缺失块合并成一个 span，
    因此一次请求永远只有一段连续字节，多区间（multipart/byteranges）用不上。
    """
    if not header or not header.startswith("bytes="):
        return None
    spec = header[len("bytes="):].split(",")[0].strip()
    if "-" not in spec:
        return None
    start_s, end_s = spec.split("-", 1)
    try:
        if start_s == "":
            length = int(end_s)
            if length <= 0:
                return None
            return max(0, file_size - length), file_size - 1
        start = int(start_s)
        end = int(end_s) if end_s else file_size - 1
    except ValueError:
        return None
    if start < 0 or start >= file_size or end < start:
        return None
    return start, min(end, file_size - 1)


class Handler(BaseHTTPRequestHandler):
    """所有 GET 路由都在这里；每次请求重新 load_config()，所以改配置即刻生效。"""
    server_version = "LocalUpdateServer/1.0"
    protocol_version = "HTTP/1.1"   # 必须 1.1，客户端 HttpClient 依赖 keep-alive 与 Content-Length

    def log_message(self, fmt, *args):
        # 默认的访问日志太吵，改成单行精简输出
        sys.stdout.write(f"  {self.address_string()} {fmt % args}\n")
        sys.stdout.flush()

    # ---------- 工具 ----------
    def send_json(self, obj, code=200):
        """JSON 响应统一带 Content-Length 与 no-store，避免清单被中间层缓存。"""
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def send_error_json(self, code, message):
        self.send_json({"error": message}, code)

    # ---------- 路由 ----------
    def do_GET(self):
        parsed = urlparse(self.path)
        path = unquote(parsed.path)
        if path.startswith("/admin") and self.client_address[0] != "127.0.0.1":
            return self.send_error_json(403, "管理页面仅允许在服务器本机使用")
        query = parse_qs(parsed.query)
        cfg = load_config()

        # 管理后台（包体管理）。放在最前面，避免被其它前缀规则截走。
        if path in ("/admin", "/admin/", "/admin/index.html"):
            return self.serve_admin_page()
        if path == "/admin/api/packages":
            return self.handle_admin_packages(cfg)
        if path == "/admin/api/stats":
            return self.handle_admin_stats(cfg)
        if path == "/admin/api/config":
            return self.send_json(cfg)

        if path in ("/api/manifest", "/api/latest"):
            return self.handle_manifest(cfg, query)
        if path == "/api/config":
            return self.send_json({
                "currentVersion": cfg["currentVersion"],
                "platform": cfg["platform"],
                "chunkSize": cfg["chunkSize"],
                "availableVersions": available_versions(),
            })
        if path == "/api/stats":
            with _stats_lock:
                data = dict(_stats)
                data["perVersion"] = dict(_stats["perVersion"])
            return self.send_json(data)
        if path.startswith("/files/"):
            return self.handle_file(cfg, path[len("/files/"):])
        if path == "/health":
            # signing 一项专为「签名静默失效」而设：客户端验不过签时，先看这里。
            signing_ok = _sign_error is None
            return self.send_json({
                "ok": signing_ok,
                "currentVersion": cfg["currentVersion"],
                "signing": {
                    "ok": signing_ok,
                    "error": _sign_error,
                    "keyPresent": os.path.isfile(SIGN_KEY_PATH),
                },
            })
        return self.send_error_json(404, f"未知路径 {path}")

    # ---------- 管理后台 ----------
    def serve_admin_page(self):
        """返回管理页 HTML。内嵌在 server.py 里，整个 server/ 目录拷走即可用。"""
        body = ADMIN_HTML.encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def handle_admin_packages(self, cfg):
        """包体列表：每个版本的大小、清单摘要、说明、是否线上版本。"""
        packages = list_packages()
        disk = free_space(PACKAGES_DIR)
        self.send_json({
            "currentVersion": cfg.get("currentVersion"),
            "platform": cfg.get("platform"),
            "chunkSize": cfg.get("chunkSize"),
            "host": cfg.get("host"),
            "port": cfg.get("port"),
            "minUpdaterVersion": cfg.get("minUpdaterVersion"),
            "packagesDir": PACKAGES_DIR,
            "freeSpace": disk,
            "packages": packages,
        })

    def handle_admin_stats(self, cfg):
        """
        运行期传输统计 + 磁盘占用。管理页每 3 秒轮询一次，用来画「本次发出去多少」。
        """
        with _stats_lock:
            data = {
                "totalBytes": _stats["totalBytes"],
                "requests": _stats["requests"],
                "startedAt": _stats["startedAt"],
                "perVersion": {k: dict(v) for k, v in _stats["perVersion"].items()},
            }
        data["uptimeSeconds"] = int(time.time() - data["startedAt"])
        data["currentVersion"] = cfg.get("currentVersion")
        data["freeSpace"] = free_space(PACKAGES_DIR)
        self.send_json(data)

    # ---------- 管理写操作 ----------
    def do_POST(self):
        parsed = urlparse(self.path)
        path = unquote(parsed.path)
        if path.startswith("/admin") and self.client_address[0] != "127.0.0.1":
            return self.send_error_json(403, "管理页面仅允许在服务器本机使用")
        if self.headers.get_content_type() != "application/json":
            return self.send_error_json(415, "需要 JSON 请求")
        if not path.startswith("/admin/api/"):
            return self.send_error_json(404, f"未知路径 {path}")

        try:
            length = int(self.headers.get("Content-Length") or 0)
            raw = self.rfile.read(length) if length else b"{}"
            body = json.loads(raw.decode("utf-8")) if raw.strip() else {}
            if not isinstance(body, dict):
                raise ValueError("请求体必须是 JSON 对象")
        except (ValueError, UnicodeDecodeError) as e:
            return self.send_error_json(400, "请求体解析失败：%s" % e)

        cfg = load_config()

        if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", str(body.get("version", ""))):
            return self.send_error_json(400, "版本号应为三段数字")
        if path == "/admin/api/set-current":
            return self.admin_set_current(cfg, body)
        if path == "/admin/api/delete-package":
            return self.admin_delete_package(cfg, body)
        if path == "/admin/api/notes":
            return self.admin_save_notes(cfg, body)
        if path == "/admin/api/rebuild-manifest":
            return self.admin_rebuild_manifest(cfg, body)
        return self.send_error_json(404, f"未知路径 {path}")

    def admin_set_current(self, cfg, body):
        """
        切线上版本。这是「发布 / 回滚」的唯一开关，客户端只认 currentVersion。

        校验：目标必须真的存在包体目录。切到一个不存在的版本会让 /api/manifest 404，
        客户端判「跳过更新」——看着像没事，实际所有人卡在旧版本。
        """
        version = str(body.get("version") or "").strip()
        if not version:
            return self.send_error_json(400, "缺少 version")
        if not os.path.isdir(os.path.join(PACKAGES_DIR, version)):
            return self.send_error_json(
                400, "包体目录不存在：packages/%s，无法切到这个版本" % version)

        manifest, error = get_manifest(version, cfg)
        if not manifest or not manifest.get("sig"):
            return self.send_error_json(400, error or "无法启用未签名版本")
        old = cfg.get("currentVersion")
        save_config({"currentVersion": version})
        # 切版本前顺手把两份说明的 published 标记同步一下，管理页的徽标才对得上
        try:
            for name, flag in ((version, True), (old, False)):
                if not name:
                    continue
                p = notes_path(name)
                if not os.path.isfile(p):
                    continue
                with open(p, "r", encoding="utf-8") as f:
                    data = json.load(f)
                if bool(data.get("published")) == flag:
                    continue
                data["published"] = flag
                with open(p, "w", encoding="utf-8") as f:
                    json.dump(data, f, ensure_ascii=False, indent=2)
                    f.write("\n")
        except (OSError, ValueError):
            pass
        self.send_json({"ok": True, "currentVersion": version, "previousVersion": old,
                        "message": "线上版本 %s → %s（即刻生效，无需重启）" % (old, version)})

    def admin_delete_package(self, cfg, body):
        version = str(body.get("version") or "").strip()
        if not version:
            return self.send_error_json(400, "缺少 version")
        ok, message = delete_package(version, cfg)
        if not ok:
            return self.send_error_json(400, message)
        self.send_json({"ok": True, "message": message})

    def admin_save_notes(self, cfg, body):
        version = str(body.get("version") or "").strip()
        if not version:
            return self.send_error_json(400, "缺少 version")
        ok, message = update_notes(version,
                                   str(body.get("title") or ""),
                                   str(body.get("notes") or ""))
        if not ok:
            return self.send_error_json(400, message)
        self.send_json({"ok": True, "message": message})

    def admin_rebuild_manifest(self, cfg, body):
        """
        强制重建某版本的清单（会重新算分块哈希 + 重新签名，大包要几十秒）。

        什么时候需要：包体目录被人手工改过、清单缓存疑似损坏、或者换了签名私钥。
        正常情况下服务端会自己判断失效，这个按钮只是「别猜了，重算一遍」。
        """
        version = str(body.get("version") or "").strip()
        if not version:
            return self.send_error_json(400, "缺少 version")
        pkg = os.path.join(PACKAGES_DIR, version)
        if not os.path.isdir(pkg):
            return self.send_error_json(400, "包体目录不存在：packages/%s" % version)

        mp = manifest_path(version)
        if os.path.isfile(mp):
            try:
                os.remove(mp)
            except OSError as e:
                return self.send_error_json(500, "删除旧清单失败：%s" % e)

        manifest, err = get_manifest(version, cfg)
        if manifest is None:
            return self.send_error_json(500, "重建清单失败：%s" % err)
        self.send_json({
            "ok": True,
            "message": "已重建 %s 的清单：%s 个文件 / %.1f MB，%s" % (
                version, manifest["fileCount"],
                manifest["totalBytes"] / 1048576.0,
                "已签名" if manifest.get("sig") else "未签名（检查 openssl）"),
            "hasSignature": bool(manifest.get("sig")),
        })

    def handle_manifest(self, cfg, query):
        """
        阶段 B 第 1 步：客户端问「有没有新版本」。
        version 参数缺省时取 config.currentVersion；带 current 且一致就回 204，
        连清单 JSON 都不发，省掉一次大响应。
        """
        version = (query.get("version") or [cfg["currentVersion"]])[0]
        if not version:
            self.send_response(204)
            self.end_headers()
            return
        manifest, err = get_manifest(version, cfg)
        if manifest is None:
            return self.send_error_json(404, err)
        if not manifest.get("sig"):
            return self.send_error_json(503, "清单未签名")
        current = (query.get("current") or [None])[0]
        # 客户端带上本地版本号时，版本一致直接回 204，省掉一次清单传输
        if current == manifest["version"]:
            self.send_response(204)
            self.send_header("X-Latest-Version", manifest["version"])
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        # 更新说明在响应时附加，不落进清单缓存（见 load_notes 的说明）。
        # 客户端只把它当展示文案，验签时按字段值重建规范串，多出的字段不参与。
        # 这里拷一份再改，避免把 notes 塞进内存里共享的缓存对象（下一版会串味）。
        payload = dict(manifest)
        notes = load_notes(manifest["version"])
        if notes:
            payload["notes"] = notes
        self.send_json(payload)

    def handle_file(self, cfg, rest):
        """
        阶段 B 第 3 步：按 Range 给字节。

        服务端不「算差异」，只是从 packages/<version>/ 里 seek 出客户端要的那一段。
        客户端要哪一段由它在本地逐块比对后决定，所以这里看到的请求天然就是差异量。
        """
        # rest = "<version>/<相对路径>"
        if "/" not in rest:
            return self.send_error_json(400, "路径格式应为 /files/<version>/<path>")
        version, rel = rest.split("/", 1)
        if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version) or not rel:
            return self.send_error_json(400, "路径格式应为 /files/<version>/<path>")
        pkg_dir = os.path.join(PACKAGES_DIR, version)
        target = os.path.normpath(os.path.join(pkg_dir, rel))
        # 防目录穿越：URL 里出现 ../ 也要落在包目录内
        if not os.path.abspath(target).startswith(os.path.abspath(pkg_dir) + os.sep):
            return self.send_error_json(403, "非法路径")
        if not os.path.isfile(target):
            return self.send_error_json(404, f"文件不存在: {version}/{rel}")

        size = os.path.getsize(target)
        rng = parse_range(self.headers.get("Range"), size)
        start, end = rng if rng else (0, size - 1)
        length = end - start + 1

        self.send_response(206 if rng else 200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(length))
        self.send_header("Accept-Ranges", "bytes")
        if rng:
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.end_headers()

        # 流式写出：一次只读 64 KB，几百 MB 的包也不会把内存吃满
        with open(target, "rb") as f:
            f.seek(start)
            remaining = length
            while remaining > 0:
                block = f.read(min(65536, remaining))
                if not block:
                    break
                try:
                    self.wfile.write(block)
                except (BrokenPipeError, ConnectionResetError):
                    return
                remaining -= len(block)

        # 只统计真正写出去的字节；这是验证增量率最直接的数字
        with _stats_lock:
            _stats["totalBytes"] += length
            _stats["requests"] += 1
            per = _stats["perVersion"].setdefault(version, {"bytes": 0, "requests": 0})
            per["bytes"] += length
            per["requests"] += 1

    def do_HEAD(self):
        self.do_GET()


class Server(ThreadingHTTPServer):
    """多线程：客户端 4 路并发 Range 请求时不会互相排队。"""
    daemon_threads = True
    allow_reuse_address = True


def main():
    parser = argparse.ArgumentParser(description="本地增量更新分发服务")
    parser.add_argument("--port", type=int, default=None, help="监听端口（默认取 config.json）")
    parser.add_argument("--host", default=None,
                        help="监听地址（默认取 config.json 的 host；0.0.0.0 表示开放给局域网）")
    args = parser.parse_args()

    os.makedirs(PACKAGES_DIR, exist_ok=True)
    os.makedirs(MANIFESTS_DIR, exist_ok=True)
    if not os.path.isfile(CONFIG_PATH):
        with open(CONFIG_PATH, "w", encoding="utf-8") as f:
            json.dump(DEFAULT_CONFIG, f, ensure_ascii=False, indent=2)
        print(f"已生成默认配置 {CONFIG_PATH}")

    cfg = load_config()
    port = args.port or int(cfg["port"])
    host = args.host or str(cfg.get("host", "127.0.0.1"))
    all_interfaces = host in ("0.0.0.0", "", "*")

    print("=" * 62)
    print(" 本地增量更新分发服务")
    if all_interfaces:
        print(f"   监听地址 : {host}:{port}（已开放局域网）")
        ips = local_ipv4_addresses()
        if ips:
            for ip in ips:
                print(f"   局域网   : http://{ip}:{port}")
        else:
            print("   局域网   : （没探测到局域网 IP，检查网络连接）")
        print("   本机     : http://127.0.0.1:%d" % port)
    else:
        print(f"   监听地址 : http://{host}:{port}（仅本机可访问）")
    print(f"   管理后台 : http://127.0.0.1:{port}/admin")
    print(f"   当前版本 : {cfg['currentVersion']}   (改 config.json 即刻生效)")
    print(f"   平台     : {cfg['platform']}   分块大小: {cfg['chunkSize']} B")
    print(f"   可用版本 : {', '.join(available_versions()) or '（空）'}")
    print(f"   包体目录 : {PACKAGES_DIR}")
    print("=" * 62)

    httpd = Server((host, port), Handler)
    lan = None
    if not args.host and host == "127.0.0.1" and cfg.get("lanHost"):
        try:
            lan = Server((cfg["lanHost"], port), Handler)
            threading.Thread(target=lan.serve_forever, daemon=True).start()
            print(f"   WLAN : http://{cfg['lanHost']}:{port}")
        except OSError as exc:
            print(f"WLAN listener unavailable: {exc}", flush=True)
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        print("\n服务已停止。")
        with _stats_lock:
            total = _stats["totalBytes"]
            print(f"本次共发出 {total} 字节（{total / 1048576:.2f} MB），"
                  f"请求 {_stats['requests']} 次")
    finally:
        if lan is not None:
            lan.shutdown()
            lan.server_close()
        httpd.server_close()


# =============================================================================
# 管理后台页面（内嵌）
#
# 为什么内嵌在 server.py 而不是单独一个 html 文件：整个 server/ 目录的设计目标是
# 「拷走就能跑」，多个文件会多一处容易漏拷、容易被 git 忽略规则误伤的依赖。
# 代价是这个字符串不能让编辑器语法高亮，所以这里只写纯静态 HTML/CSS/JS，不引入任何构建步骤。
#
# 安全红线：这些接口**没有鉴权**。任何能访问到本端口的人都能切版本、删包体。
# 只在开发机 / 内网使用，别把端口暴露到公网。页面顶部有常驻的红色提示条。
# =============================================================================
ADMIN_HTML = r"""<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Unity 更新服务管理</title>
<style>
  :root {
    --bg: #f5f6f8;
    --panel: #ffffff;
    --border: #e3e6ec;
    --text: #1f2430;
    --muted: #6b7280;
    --line: #eef0f4;
    --accent: #2f6fed;
    --accent-soft: #eaf0fe;
    --ok: #12805c;
    --ok-soft: #e6f6f0;
    --warn: #a35b00;
    --warn-soft: #fdf1e0;
    --danger: #c02b2b;
    --danger-soft: #fdeaea;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0; background: var(--bg); color: var(--text);
    font: 14px/1.6 -apple-system, "Segoe UI", "Microsoft YaHei", sans-serif;
  }
  .wrap { max-width: 1180px; margin: 0 auto; padding: 22px 20px 60px; }

  /* 顶部危险提示 */
  .danger-bar {
    background: var(--danger-soft); color: var(--danger);
    border: 1px solid #f3c9c9; border-radius: 8px;
    padding: 10px 14px; margin-bottom: 16px; font-size: 13px;
  }
  .danger-bar b { font-weight: 600; }

  header { display: flex; align-items: flex-start; gap: 18px; flex-wrap: wrap; margin-bottom: 18px; }
  h1 { font-size: 20px; margin: 0 0 4px; font-weight: 650; letter-spacing: .2px; }
  .sub { color: var(--muted); font-size: 13px; }
  header .spacer { flex: 1; }

  .facts { display: flex; gap: 10px; flex-wrap: wrap; }
  .fact {
    background: var(--panel); border: 1px solid var(--border); border-radius: 8px;
    padding: 8px 13px; min-width: 104px;
  }
  .fact .k { color: var(--muted); font-size: 11.5px; letter-spacing: .3px; }
  .fact .v { font-size: 15px; font-weight: 600; font-variant-numeric: tabular-nums; }
  .fact .v small { font-weight: 400; color: var(--muted); font-size: 12px; }

  section { background: var(--panel); border: 1px solid var(--border); border-radius: 10px; margin-bottom: 16px; }
  section > h2 {
    margin: 0; padding: 13px 16px; font-size: 13.5px; font-weight: 600;
    border-bottom: 1px solid var(--line); display: flex; align-items: center; gap: 8px;
  }
  section > h2 .hint { font-weight: 400; color: var(--muted); font-size: 12.5px; }
  section > h2 .spacer { flex: 1; }

  table { width: 100%; border-collapse: collapse; }
  th, td { padding: 11px 16px; text-align: left; border-bottom: 1px solid var(--line); vertical-align: middle; }
  th { font-size: 12px; color: var(--muted); font-weight: 600; letter-spacing: .3px; white-space: nowrap; }
  tbody tr:last-child td { border-bottom: none; }
  tbody tr.is-current { background: var(--accent-soft); }
  td.num { font-variant-numeric: tabular-nums; white-space: nowrap; }
  .ver { font-weight: 650; font-variant-numeric: tabular-nums; }

  .badge {
    display: inline-block; padding: 1px 7px; border-radius: 99px;
    font-size: 11.5px; font-weight: 600; line-height: 1.7; white-space: nowrap;
  }
  .badge.live { background: var(--accent); color: #fff; }
  .badge.ok { background: var(--ok-soft); color: var(--ok); }
  .badge.warn { background: var(--warn-soft); color: var(--warn); }
  .badge.bad { background: var(--danger-soft); color: var(--danger); }
  .badge.plain { background: #f0f2f5; color: var(--muted); }

  .notes-preview { color: var(--muted); font-size: 12.5px; max-width: 240px; overflow: hidden;
                   text-overflow: ellipsis; white-space: nowrap; }

  .acts { display: flex; gap: 6px; flex-wrap: wrap; }
  button {
    font: inherit; font-size: 12.5px; padding: 5px 11px; border-radius: 6px;
    border: 1px solid var(--border); background: #fff; color: var(--text);
    cursor: pointer; white-space: nowrap; transition: .12s;
  }
  button:hover:not(:disabled) { border-color: #c9cfda; background: #fafbfc; }
  button:disabled { opacity: .45; cursor: not-allowed; }
  button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  button.primary:hover:not(:disabled) { background: #2760d8; border-color: #2760d8; }
  button.danger { color: var(--danger); border-color: #f0cccc; }
  button.danger:hover:not(:disabled) { background: var(--danger-soft); }

  .empty { padding: 34px 16px; text-align: center; color: var(--muted); font-size: 13px; }

  .stats-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(140px, 1fr)); gap: 1px;
                background: var(--line); }
  .stat { background: var(--panel); padding: 13px 16px; }
  .stat .k { color: var(--muted); font-size: 11.5px; }
  .stat .v { font-size: 17px; font-weight: 600; font-variant-numeric: tabular-nums; }

  /* 弹窗 */
  .mask {
    position: fixed; inset: 0; background: rgba(20, 24, 33, .38);
    display: none; align-items: center; justify-content: center; padding: 20px; z-index: 20;
  }
  .mask.on { display: flex; }
  .dialog {
    background: var(--panel); border-radius: 12px; width: 100%; max-width: 560px;
    box-shadow: 0 14px 44px rgba(16, 22, 34, .22); overflow: hidden;
  }
  .dialog h3 { margin: 0; padding: 15px 18px; font-size: 15px; border-bottom: 1px solid var(--line); }
  .dialog .body { padding: 16px 18px; }
  .dialog .foot { padding: 12px 18px; border-top: 1px solid var(--line);
                  display: flex; justify-content: flex-end; gap: 8px; background: #fbfcfd; }
  label.f { display: block; margin-bottom: 13px; }
  label.f span { display: block; font-size: 12.5px; color: var(--muted); margin-bottom: 5px; }
  input[type=text], textarea {
    width: 100%; font: inherit; font-size: 13.5px; padding: 8px 10px;
    border: 1px solid var(--border); border-radius: 7px; background: #fff; color: var(--text);
  }
  input[type=text]:focus, textarea:focus { outline: 2px solid var(--accent-soft); border-color: var(--accent); }
  textarea { min-height: 118px; resize: vertical; }
  .counter { font-size: 11.5px; color: var(--muted); text-align: right; margin-top: 4px; }
  .counter.over { color: var(--warn); font-weight: 600; }

  .toast {
    position: fixed; left: 50%; bottom: 26px; transform: translateX(-50%) translateY(12px);
    background: #232a38; color: #fff; padding: 9px 17px; border-radius: 8px;
    font-size: 13px; opacity: 0; pointer-events: none; transition: .2s; max-width: 88vw; z-index: 40;
  }
  .toast.on { opacity: 1; transform: translateX(-50%) translateY(0); }
  .toast.err { background: #8f2323; }

  @media (max-width: 820px) {
    th:nth-child(4), td:nth-child(4), th:nth-child(5), td:nth-child(5) { display: none; }
    .wrap { padding: 16px 12px 50px; }
  }
</style>
</head>
<body>
<div class="wrap">

  <div class="danger-bar">
    <b>此页面没有鉴权。</b>能访问本端口的人都能切换线上版本、删除包体、修改更新说明。
    管理页仅限本机，未启用账号鉴权。不要把 <span id="portHint">8787</span> 端口暴露到公网。
  </div>

  <header>
    <div>
      <h1>更新服务管理</h1>
      <div class="sub">包体版本、发布开关与更新说明。<span id="refreshHint">每 5 秒自动刷新</span></div>
    </div>
    <div class="spacer"></div>
    <div class="facts">
      <div class="fact"><div class="k">线上版本</div><div class="v" id="factCurrent">—</div></div>
      <div class="fact"><div class="k">可用版本</div><div class="v" id="factCount">—</div></div>
      <div class="fact"><div class="k">包体占用</div><div class="v" id="factDisk">—</div></div>
      <div class="fact"><div class="k">剩余空间</div><div class="v" id="factFree">—</div></div>
    </div>
  </header>

  <section>
    <h2>
      包体版本
      <span class="hint">切「设为线上」即刻生效：客户端下次启动检查到的就是它</span>
      <span class="spacer"></span>
      <button onclick="loadPackages()">刷新</button>
    </h2>
    <table>
      <thead>
        <tr>
          <th style="width:112px">版本</th>
          <th style="width:104px">体积</th>
          <th style="width:78px">文件数</th>
          <th>状态</th>
          <th>更新说明</th>
          <th style="width:250px">操作</th>
        </tr>
      </thead>
      <tbody id="rows">
        <tr><td colspan="6" class="empty">加载中…</td></tr>
      </tbody>
    </table>
  </section>

  <section>
    <h2>运行状况 <span class="hint">本次服务启动以来的传输统计（重启会清零）</span></h2>
    <div class="stats-grid">
      <div class="stat"><div class="k">已发出字节</div><div class="v" id="sBytes">—</div></div>
      <div class="stat"><div class="k">请求次数</div><div class="v" id="sReqs">—</div></div>
      <div class="stat"><div class="k">运行时长</div><div class="v" id="sUp">—</div></div>
      <div class="stat"><div class="k">起始时间</div><div class="v" id="sStart" style="font-size:13px">—</div></div>
    </div>
    <div style="padding:12px 16px;border-top:1px solid var(--line)">
      <div class="sub" style="margin-bottom:6px">各版本实际发出的字节（验证「只下差异块」的直接证据）</div>
      <div id="perVersion" class="sub">—</div>
    </div>
  </section>

</div>

<!-- 更新说明编辑 -->
<div class="mask" id="notesMask">
  <div class="dialog">
    <h3>编辑更新说明 · <span id="notesVer">—</span></h3>
    <div class="body">
      <label class="f">
        <span>标题（会成为游戏内「发现新版本」弹窗的标题；留空则用默认标题）</span>
        <input type="text" id="notesTitle" maxlength="60" placeholder="版本说明">
      </label>
      <label class="f">
        <span>正文（显示在弹窗正文首段）</span>
        <textarea id="notesBody" placeholder="填写本次更新说明"></textarea>
      </label>
      <div class="counter" id="notesCounter">0 / 200</div>
      <div class="sub" style="margin-top:2px">
        超过 200 字的部分在游戏里会被截断成「…」（弹窗正文区容量）。
        说明不进签名、不进清单缓存，改完对下一个请求立即生效。
      </div>
    </div>
    <div class="foot">
      <button onclick="closeNotes()">取消</button>
      <button class="primary" onclick="saveNotes()">保存</button>
    </div>
  </div>
</div>

<div class="toast" id="toast"></div>

<script>
const NOTES_LIMIT = 200;
let state = { currentVersion: null, packages: [], port: 8787 };
let notesTarget = null;

function $(id) { return document.getElementById(id); }

function human(n) {
  if (n === null || n === undefined) return '—';
  if (n < 1024) return n + ' B';
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024, i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return v.toFixed(v >= 100 ? 0 : 1) + ' ' + units[i];
}

function bytes(n) { return n === null || n === undefined ? '—' : n.toLocaleString(); }

function duration(sec) {
  if (sec === null || sec === undefined) return '—';
  const d = Math.floor(sec / 86400), h = Math.floor(sec % 86400 / 3600),
        m = Math.floor(sec % 3600 / 60), s = Math.floor(sec % 60);
  if (d) return d + ' 天 ' + h + ' 小时';
  if (h) return h + ' 小时 ' + m + ' 分';
  if (m) return m + ' 分 ' + s + ' 秒';
  return s + ' 秒';
}

function toast(msg, isErr) {
  const t = $('toast');
  t.textContent = msg;
  t.className = 'toast on' + (isErr ? ' err' : '');
  clearTimeout(t._timer);
  t._timer = setTimeout(() => { t.className = 'toast'; }, isErr ? 5200 : 2600);
}

async function api(path, body) {
  const opt = body === undefined ? {} : {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  };
  const res = await fetch(path, opt);
  let data = null;
  try { data = await res.json(); } catch (e) { data = null; }
  if (!res.ok) {
    throw new Error((data && data.error) || ('HTTP ' + res.status));
  }
  return data;
}

function esc(s) {
  return String(s === null || s === undefined ? '' : s)
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function statusBadges(p) {
  const out = [];
  if (p.isCurrent) out.push('<span class="badge live">线上</span>');
  const m = p.manifest;
  if (!m) {
    out.push('<span class="badge warn">未生成清单</span>');
  } else {
    if (m.hasSignature) out.push('<span class="badge ok">已签名</span>');
    else out.push('<span class="badge bad">未签名</span>');
  }
  if (!p.exeName) out.push('<span class="badge warn">exe 异常</span>');
  return out.join(' ') || '<span class="badge plain">就绪</span>';
}

function renderPackages() {
  const rows = $('rows');
  const list = state.packages || [];
  if (!list.length) {
    rows.innerHTML = '<tr><td colspan="6" class="empty">packages/ 下还没有任何包体。' +
      '用 Unity 的「一键打包发布」，或 python tools/publish.py 先发一个。</td></tr>';
    return;
  }

  rows.innerHTML = list.map(p => {
    const m = p.manifest;
    const notes = p.notes;
    const preview = notes && (notes.title || notes.notes)
      ? esc([notes.title, notes.notes].filter(Boolean).join(' · '))
      : '<span class="badge plain">无说明</span>';
    const tip = m
      ? `文件 ${m.fileCount} 个 / 块 ${m.chunkCount} 个 / CDC 文件 ${m.cdcFileCount} 个` +
        (m.generatedAt ? `\n清单生成于 ${new Date(m.generatedAt * 1000).toLocaleString()}` : '')
      : '还没有清单缓存，客户端第一次请求时会自动生成（大包要几十秒）';
    const exeTip = p.exeName ? `主程序：${p.exeName}` : '包体根目录找不到唯一的主程序 exe';

    return `<tr class="${p.isCurrent ? 'is-current' : ''}">
      <td class="ver">v${esc(p.version)}</td>
      <td class="num" title="${esc(tip)}">${human(p.totalBytes)}</td>
      <td class="num">${bytes(p.fileCount)}</td>
      <td title="${esc(exeTip)}">${statusBadges(p)}</td>
      <td><div class="notes-preview" title="${preview}">${preview}</div></td>
      <td>
        <div class="acts">
          <button class="primary" ${p.isCurrent ? 'disabled' : ''}
            onclick="setCurrent('${esc(p.version)}')">${p.isCurrent ? '当前线上' : '设为线上'}</button>
          <button onclick="openNotes('${esc(p.version)}')">说明</button>
          <button onclick="rebuild('${esc(p.version)}')">重建清单</button>
          <button class="danger" ${p.isCurrent ? 'disabled title="不能删除当前线上版本"' : ''}
            onclick="delPkg('${esc(p.version)}')">删除</button>
        </div>
      </td>
    </tr>`;
  }).join('');
}

async function loadPackages() {
  try {
    const data = await api('/admin/api/packages');
    state.packages = data.packages || [];
    state.currentVersion = data.currentVersion;
    state.port = data.port || 8787;

    $('factCurrent').textContent = data.currentVersion ? 'v' + data.currentVersion : '—';
    $('factCount').textContent = state.packages.length;
    const used = state.packages.reduce((a, b) => a + (b.totalBytes || 0), 0);
    $('factDisk').textContent = human(used);
    $('factFree').textContent = human(data.freeSpace);
    $('portHint').textContent = data.port || 8787;

    renderPackages();
  } catch (e) {
    $('rows').innerHTML = '<tr><td colspan="6" class="empty">读取失败：' + esc(e.message) + '</td></tr>';
    toast('读取包体列表失败：' + e.message, true);
  }
}

async function loadStats() {
  try {
    const s = await api('/admin/api/stats');
    $('sBytes').textContent = human(s.totalBytes);
    $('sReqs').textContent = bytes(s.requests);
    $('sUp').textContent = duration(s.uptimeSeconds);
    $('sStart').textContent = new Date(s.startedAt * 1000).toLocaleString();

    const pv = s.perVersion || {};
    const keys = Object.keys(pv);
    $('perVersion').innerHTML = keys.length
      ? keys.sort().map(k => `v${esc(k)}：${human(pv[k].bytes)} / ${bytes(pv[k].requests)} 次`).join('　·　')
      : '本次还没有客户端来拉过包';
  } catch (e) { /* 统计失败不打扰用户 */ }
}

async function setCurrent(version) {
  if (!confirm('把线上版本切到 v' + version + '？\n\n客户端下次启动检查更新时就会收到它。')) return;
  try {
    const r = await api('/admin/api/set-current', { version });
    toast(r.message || '已切换');
    await loadPackages();
  } catch (e) { toast('切换失败：' + e.message, true); }
}

async function delPkg(version) {
  if (!confirm('删除 v' + version + ' 的包体、清单和更新说明？\n\n磁盘上的文件会被真正删掉，无法撤销。')) return;
  try {
    const r = await api('/admin/api/delete-package', { version });
    toast(r.message || '已删除');
    await loadPackages();
  } catch (e) { toast('删除失败：' + e.message, true); }
}

async function rebuild(version) {
  if (!confirm('重建 v' + version + ' 的清单？\n\n会重新计算全部分块哈希并重新签名，' +
               '包体大的话要几十秒。期间客户端请求会等这次重建完成。')) return;
  toast('正在重建清单，请稍候…');
  try {
    const r = await api('/admin/api/rebuild-manifest', { version });
    toast(r.message || '已重建');
    await loadPackages();
  } catch (e) { toast('重建失败：' + e.message, true); }
}

function openNotes(version) {
  notesTarget = version;
  const p = (state.packages || []).find(x => x.version === version);
  const n = p && p.notes;
  $('notesVer').textContent = 'v' + version;
  $('notesTitle').value = n ? (n.title || '') : '';
  $('notesBody').value = n ? (n.notes || '') : '';
  updateCounter();
  $('notesMask').classList.add('on');
  setTimeout(() => $('notesTitle').focus(), 30);
}

function closeNotes() {
  notesTarget = null;
  $('notesMask').classList.remove('on');
}

function updateCounter() {
  const len = $('notesBody').value.length;
  const el = $('notesCounter');
  el.textContent = len + ' / ' + NOTES_LIMIT;
  el.className = 'counter' + (len > NOTES_LIMIT ? ' over' : '');
}

async function saveNotes() {
  if (!notesTarget) return;
  try {
    const r = await api('/admin/api/notes', {
      version: notesTarget,
      title: $('notesTitle').value,
      notes: $('notesBody').value
    });
    toast(r.message || '已保存');
    closeNotes();
    await loadPackages();
  } catch (e) { toast('保存失败：' + e.message, true); }
}

$('notesBody').addEventListener('input', updateCounter);
$('notesMask').addEventListener('click', e => { if (e.target.id === 'notesMask') closeNotes(); });
document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && $('notesMask').classList.contains('on')) closeNotes();
});

loadPackages();
loadStats();
setInterval(loadStats, 3000);
setInterval(() => { if (!document.hidden) loadPackages(); }, 5000);
</script>
</body>
</html>
"""


if __name__ == "__main__":
    main()
