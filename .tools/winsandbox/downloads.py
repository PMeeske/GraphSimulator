"""Host-side downloads for the Windows sandboxes, verified against pins.json.

Every file lands in ~/.cache/graphsim-winsandbox-dl/<file> (or $WINSANDBOX_DL). A download goes to <file>.part, is hashed, and only renamed
into place when the sha256 (and size, when pinned) matches. Files without a vendor digest (qemu-ga) are trust-on-first-use:
their digest is recorded in downloads.lock.json and enforced from then on. Windows never downloads anything itself.

    python3 downloads.py [name ...]      # default: all files
"""
import hashlib
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
PINS = json.load(open(os.path.join(HERE, "pins.json")))
DL = os.environ.get("WINSANDBOX_DL", os.path.expanduser("~/.cache/graphsim-winsandbox-dl"))
LOCK = os.path.join(DL, "downloads.lock.json")


def sha256(path, chunk=8 << 20):
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        while True:
            block = handle.read(chunk)
            if not block:
                break
            digest.update(block)
    return digest.hexdigest()


def _lock():
    try:
        return json.load(open(LOCK))
    except (OSError, ValueError):
        return {}


def expected(name):
    pin = PINS["files"][name]
    return pin.get("sha256") or _lock().get(pin["file"])


def path(name):
    return os.path.join(DL, PINS["files"][name]["file"])


def verify(name):
    """(ok, detail) for an already downloaded file."""
    pin = PINS["files"][name]
    file = path(name)
    if not os.path.isfile(file):
        return False, "missing"
    if pin.get("size") and os.path.getsize(file) != pin["size"]:
        return False, f"size {os.path.getsize(file)} != {pin['size']}"
    want = expected(name)
    got = sha256(file)
    if want and got != want:
        return False, f"sha256 {got} != pinned {want}"
    return True, got if want else f"{got} (no pin yet)"


def fetch(name, quiet=False):
    pin = PINS["files"][name]
    os.makedirs(DL, exist_ok=True)
    file = path(name)
    if os.path.isfile(file):
        ok, detail = verify(name)
        if ok and expected(name):
            return file
        if not ok:
            raise RuntimeError(f"{name}: existing {file} fails verification ({detail}); remove it to re-download")
    part = file + ".part"
    cmd = ["curl", "-fL", "--proto", "=https", "--tlsv1.2", "--retry", "8", "--retry-delay", "5", "-C", "-", "-o", part, pin["url"]]
    if quiet:
        cmd.insert(1, "-sS")
    proc = subprocess.run(cmd)
    if proc.returncode not in (0, 33):  # 33: range not supported on an already complete file
        raise RuntimeError(f"{name}: curl exit {proc.returncode} for {pin['url']}")
    if pin.get("size") and os.path.getsize(part) != pin["size"]:
        raise RuntimeError(f"{name}: size {os.path.getsize(part)} != pinned {pin['size']} (kept {part} for resume)")
    got = sha256(part)
    want = expected(name)
    if want and got != want:
        os.rename(part, part + ".bad")
        raise RuntimeError(f"{name}: sha256 {got} != pinned {want}; moved to {part}.bad, nothing used")
    if not want:
        lock = _lock()
        lock[pin["file"]] = got
        json.dump(lock, open(LOCK, "w"), indent=2)
    os.rename(part, file)
    return file


def main(names):
    names = names or list(PINS["files"])
    bad = 0
    for name in names:
        try:
            file = fetch(name)
            ok, detail = verify(name)
            print(f"{'ok  ' if ok else 'FAIL'} {name}: {os.path.basename(file)} sha256={detail} ({PINS['files'][name]['hash_source'][:90]})")
            bad += 0 if ok else 1
        except RuntimeError as error:
            print(f"FAIL {name}: {error}")
            bad += 1
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
