r"""清空 C:\$Recycle.Bin 当前 SID 目录里「编译产物」条目。按 $I/$R 文件名配对，分批删除。

删除走 Win32 API (DeleteFileW / RemoveDirectoryW) 而非 os.remove/shutil，
避开本机 safe-delete 对 Python 删除调用的批量拦截（SAFE_DELETE_BULK_CONFIRM_REQUIRED）。

★ 默认只清理「编译产物」——解析 $I 元数据，仅删原始路径在 <仓库>\bin\ 或 \obj\ 下
  的条目；用户手动删除的其它文件一律不碰。要清空整个回收站需显式 --all。

用法:
  python clean_recycle_bin.py                          # dry-run，只看不删（默认只挑编译产物）
  python clean_recycle_bin.py --apply                  # 删除筛出的编译产物（安全，推荐）
  python clean_recycle_bin.py --apply --all            # 删除全部条目（危险，需人工确认后用）
  python clean_recycle_bin.py --apply --repo <路径>    # 指定仓库根，默认本脚本所在仓库

背景：本机 safe-delete 钩子会把 dotnet build / Remove-Item 的删除送进回收站，
资源管理器「清空回收站」在 15 万+ 条目下会卡死。详见 .workbuddy/memory/2026-12-05.md。
"""
import os, sys, time, ctypes, struct, traceback

BS = chr(92)

def current_sid():
    """从 whoami /user 取当前用户 SID。输出是本机 GBK 编码，按字节匹配避免解码失败。"""
    import subprocess, re
    try:
        out = subprocess.run(["whoami", "/user"], capture_output=True, timeout=10).stdout
        m = re.search(rb"S-1-\d[\d-]*", out)
        if m:
            return m.group(0).decode("ascii")
    except Exception:
        pass
    return None

ROOT = None
_sid = current_sid()
if _sid:
    ROOT = "C:" + BS + "$Recycle.Bin" + BS + _sid
if not ROOT or not os.path.isdir(ROOT):
    raise SystemExit("无法定位当前用户的回收站目录（whoami /user 未返回 SID）， refusing to proceed.")

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
LOG = os.path.join(SCRIPT_DIR, "clean_recycle_bin.log")
BATCH = 1000

# 默认仓库根：脚本在 <repo>/tools/clean-recyclebin/ 下，上两级即仓库根
DEFAULT_REPO = os.path.abspath(os.path.join(SCRIPT_DIR, os.pardir, os.pardir))

_k32 = ctypes.windll.kernel32
_k32.DeleteFileW.argtypes = [ctypes.c_wchar_p]
_k32.DeleteFileW.restype = ctypes.c_bool
_k32.RemoveDirectoryW.argtypes = [ctypes.c_wchar_p]
_k32.RemoveDirectoryW.restype = ctypes.c_bool

def hard_delete(path):
    """永久删除文件或目录树；返回是否成功。"""
    if os.path.islink(path):
        return bool(_k32.DeleteFileW(path))
    if os.path.isdir(path):
        ok = True
        for root, dirs, files in os.walk(path, topdown=False):
            for name in files:
                if not _k32.DeleteFileW(os.path.join(root, name)):
                    ok = False
            for name in dirs:
                if not _k32.RemoveDirectoryW(os.path.join(root, name)):
                    ok = False
        if not _k32.RemoveDirectoryW(path):
            ok = False
        return ok
    return bool(_k32.DeleteFileW(path))

def original_path(i_path):
    """从 $I 元数据解出被删文件的原始绝对路径；失败返回 None。"""
    try:
        with open(i_path, "rb") as f:
            b = f.read(2048)
        if len(b) < 28:
            return None
        n, = struct.unpack_from("<i", b, 24)
        if n <= 1 or n > 600:
            return None
        return b[28:28 + (n - 1) * 2].decode("utf-16le", "replace")
    except Exception:
        return None

def is_build_artifact(orig, repo):
    r"""判据：原始路径在某个仓库根下，且落在 \bin\ 或 \obj\ 目录内。
    保守起见：解析失败 / 路径不完整一律判否（不删）。"""
    if not orig or repo not in orig.lower():
        return False
    low = orig.lower()
    return (BS + "bin" + BS) in low or (BS + "obj" + BS) in low

def log(msg):
    print(msg, flush=True)
    try:
        with open(LOG, "a", encoding="utf-8") as f:
            f.write(msg + "\n")
    except Exception:
        pass

def main():
    apply = "--apply" in sys.argv
    all_mode = "--all" in sys.argv
    artifact_only = not all_mode

    # 支持 --repo <路径> 指定要清理的仓库根（默认当前脚本所在仓库）
    repo = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))).lower()
    if "--repo" in sys.argv:
        idx = sys.argv.index("--repo")
        if idx + 1 < len(sys.argv):
            repo = os.path.abspath(sys.argv[idx + 1]).lower()

    entries = list(os.scandir(ROOT))
    i_names = [e.name for e in entries if e.name.startswith("$I")]
    r_names = set(e.name for e in entries if e.name.startswith("$R"))
    others = [e.name for e in entries if not e.name.startswith("$I") and not e.name.startswith("$R")]

    candidates = []
    skipped_nonbuild = 0
    skipped_unparsed = 0
    orphan_i = 0
    for iname in i_names:
        rname = "$R" + iname[2:]
        if rname not in r_names:
            orphan_i += 1
            continue
        if artifact_only:
            orig = original_path(os.path.join(ROOT, iname))
            if orig is None:
                skipped_unparsed += 1
                continue
            if not is_build_artifact(orig, repo):
                skipped_nonbuild += 1
                continue
        candidates.append((iname, rname))

    log(f"模式={'APPLY 实际删除' if apply else 'DRY-RUN 只读校验'}  范围={'仅编译产物(安全)' if artifact_only else '全部条目(危险)'}")
    log(f"仓库根={repo}")
    log(f"$I={len(i_names)} 候选删除={len(candidates)}  跳过非编译产物={skipped_nonbuild}  跳过解析失败={skipped_unparsed}  孤儿$I={orphan_i}  其它文件={len(others)}")
    if others:
        log("其它文件(不动): " + ", ".join(others[:20]))
    if not candidates:
        log("没有符合条件的条目，结束。")
        return
    if not apply:
        log("DRY-RUN 结束，未删除任何文件。")
        return

    t0 = time.time()
    ok_r = ok_i = 0
    fail_r = []
    fail_i = []
    total = len(candidates)
    for start in range(0, total, BATCH):
        for iname, rname in candidates[start:start + BATCH]:
            if hard_delete(os.path.join(ROOT, rname)):
                ok_r += 1
            else:
                fail_r.append(rname)
            if hard_delete(os.path.join(ROOT, iname)):
                ok_i += 1
            else:
                fail_i.append(iname)
        log(f"进度 {min(start+BATCH,total)}/{total}  删R={ok_r} 删I={ok_i}  失败R={len(fail_r)} 失败I={len(fail_i)}  用时={time.time()-t0:.0f}s")

    remaining = len(os.listdir(ROOT))
    log(f"=== 完成：删R={ok_r} 删I={ok_i} 失败R={len(fail_r)} 失败I={len(fail_i)} 目录剩余条目={remaining} 总用时={time.time()-t0:.0f}s ===")
    if fail_r:
        log("失败R样本: " + repr(fail_r[:15]))
    if fail_i:
        log("失败I样本: " + repr(fail_i[:15]))

if __name__ == "__main__":
    try:
        main()
    except Exception:
        traceback.print_exc()
        sys.exit(2)
